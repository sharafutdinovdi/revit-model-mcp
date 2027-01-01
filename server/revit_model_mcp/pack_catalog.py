"""Pack catalog: list published packs, download one and verify it before it reaches the exchange folder.

The store build does not ship this module. The catalog is an index of packs. A downloaded file is checked against the
catalog SHA-256 and size before it is parsed, then against its own fingerprints, and it is written to the
exchange folder only. Installation still goes through the review and confirmation of revit_install_pack.
"""

from __future__ import annotations

import asyncio
import hashlib
import json
import os
import re
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from mcp.server.mcpserver.exceptions import ToolError

from revit_model_mcp.actions import ProcessId
from revit_model_mcp.atomic_write import write_new_file
from revit_model_mcp.pack_contract import (
    PACK_DESCRIBE,
    PACK_MAX_BYTES,
    PackFileError,
    check_pack_metadata,
    compare_versions,
    validate_pack_file,
)
from revit_model_mcp.pack_transfer import PACK_SUFFIX, Digest, ensure_exchange_root, exchange_root
from revit_model_mcp.packs import PackId, PackTools, Result, ToolNames, response_data
from revit_model_mcp.policy import policy_gate
from revit_model_mcp.revit_channel import RevitChannelError

CATALOG_FORMAT = "revit-model-mcp/pack-catalog"
CATALOG_FORMAT_VERSION = 1
DEFAULT_CATALOG_URL = (
    "https://raw.githubusercontent.com/sharafutdinovdi/revit-model-mcp-packs/main/index.json"
)
CATALOG_URL_ENVIRONMENT = "REVIT_MCP_PACK_CATALOG_URL"
CATALOG_LIMIT = 2 * 1024 * 1024
MAX_CATALOG_PACKS = 500
FETCH_TIMEOUT = 15
PACK_DOWNLOAD_DEADLINE = 120
CATALOG_INSTALLED_LOOKUPS = 25
CATALOG_LOOKUP_CONCURRENCY = 4
# The describe route only needs a well-formed digest here; the review it returns is discarded unconfirmed.
CATALOG_LOOKUP_BINDING = "0" * 64
_CHUNK = 64 * 1024
_MAX_REDIRECTS = 3
_HEX64 = re.compile(r"[0-9a-f]{64}")
_ENTRY_KEYS = (
    "id",
    "name",
    "version",
    "description",
    "publisher",
    "minProductVersion",
    "revitYears",
    "capabilities",
    "toolCount",
    "fingerprint",
    "downloadUrl",
    "sha256",
    "sizeBytes",
)
_OPTIONAL_ENTRY_KEYS = ("source", "testedRevitYears")
_ROOT_KEYS = {"format", "formatVersion", "packs"}
_OPTIONAL_ROOT_KEYS = {"catalogId", "name", "updatedAt"}
_SOURCE_KEYS = {"repository", "path"}
_OPTIONAL_SOURCE_KEYS = {"commit"}


class PackCatalogError(Exception):
    """A catalog or download problem with a message that is safe to show to the user."""


@dataclass(frozen=True)
class CatalogEntry:
    id: str
    name: str
    version: str
    description: str
    publisher: str
    min_product_version: str
    revit_years: tuple[int, ...]
    capabilities: tuple[str, ...]
    tool_count: int
    fingerprint: str
    download_url: str
    sha256: str
    size_bytes: int
    source: dict[str, str] | None = None
    tested_revit_years: tuple[int, ...] | None = None


def check_https_url(url: str) -> str:
    """An absolute HTTPS URL without credentials or a fragment."""
    message = "Catalog URLs must be absolute HTTPS URLs without credentials or fragments."
    if (
        not isinstance(url, str)
        or not url.startswith("https://")
        or len(url) > 2048
        or not url.isascii()
        or any(ord(character) <= 32 or character in '\\"<>^`{|}' for character in url)
        or "#" in url
    ):
        raise PackCatalogError(message)
    try:
        parts = urllib.parse.urlsplit(url)
        host = parts.hostname
    except ValueError as error:
        raise PackCatalogError(message) from error
    if not host or "@" in parts.netloc or parts.username is not None or parts.password is not None:
        raise PackCatalogError(message)
    return url


def catalog_url(url: str | None = None) -> str:
    """The catalog URL: an explicit URL, then REVIT_MCP_PACK_CATALOG_URL, then the default."""
    if url is None:
        url = os.environ.get(CATALOG_URL_ENVIRONMENT, "").strip() or DEFAULT_CATALOG_URL
    return check_https_url(url)


class _HttpsOnlyRedirects(urllib.request.HTTPRedirectHandler):
    max_redirections = _MAX_REDIRECTS

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        check_https_url(newurl)
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def _open(url: str, timeout: float):
    """The single network seam. Tests replace it; it returns a context manager with read()."""
    opener = urllib.request.build_opener(_HttpsOnlyRedirects)
    request = urllib.request.Request(  # noqa: S310 - the URL is validated as HTTPS
        url, headers={"User-Agent": "revit-model-mcp", "Accept": "*/*"}
    )
    return opener.open(request, timeout=timeout)


def _download(url: str, limit: int, deadline: float) -> bytes:
    check_https_url(url)
    started = time.monotonic()
    try:
        with _open(url, FETCH_TIMEOUT) as response:
            final = response.geturl() if hasattr(response, "geturl") else url
            check_https_url(final)
            length = getattr(response, "headers", {}).get("Content-Length")
            if length is not None and length.isdigit() and int(length) > limit:
                raise PackCatalogError(f"The download is larger than the {limit} byte limit.")
            body = bytearray()
            while True:
                chunk = response.read(min(_CHUNK, limit + 1 - len(body)))
                if not chunk:
                    break
                body += chunk
                if len(body) > limit:
                    raise PackCatalogError(f"The download is larger than the {limit} byte limit.")
                if time.monotonic() - started > deadline:
                    raise PackCatalogError("The download timed out.")
            return bytes(body)
    except PackCatalogError:
        raise
    except urllib.error.HTTPError as error:
        raise PackCatalogError(f"The server answered HTTP {error.code}.") from error
    except (urllib.error.URLError, OSError, ValueError) as error:
        reason = getattr(error, "reason", error)
        raise PackCatalogError(
            f"The pack catalog could not be reached ({type(reason).__name__}). "
            "Check the internet connection, or open the pack file from disk instead."
        ) from error


def _object_pairs(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate property")
        result[key] = value
    return result


def _text(fields: dict[str, Any], name: str) -> str:
    value = fields[name]
    if not isinstance(value, str):
        raise PackCatalogError(f"Catalog field {name} must be a string.")
    return value


def _hex(fields: dict[str, Any], name: str) -> str:
    value = _text(fields, name)
    if not _HEX64.fullmatch(value):
        raise PackCatalogError(f"Catalog field {name} must be 64 lowercase hexadecimal characters.")
    return value


def _number(fields: dict[str, Any], name: str, minimum: int, maximum: int) -> int:
    value = fields[name]
    if isinstance(value, bool) or not isinstance(value, int) or not minimum <= value <= maximum:
        raise PackCatalogError(
            f"Catalog field {name} must be an integer from {minimum} to {maximum}."
        )
    return value


def _list(fields: dict[str, Any], name: str, kind: type) -> list:
    value = fields[name]
    if not isinstance(value, list) or any(
        isinstance(item, bool) or not isinstance(item, kind) for item in value
    ):
        raise PackCatalogError(f"Catalog field {name} must be an array of {kind.__name__} values.")
    return value


def _source(value: Any) -> dict[str, str]:
    if (
        not isinstance(value, dict)
        or not _SOURCE_KEYS <= set(value)
        or set(value) - _SOURCE_KEYS - _OPTIONAL_SOURCE_KEYS
    ):
        raise PackCatalogError(
            "Catalog field source must list repository, path and optional commit."
        )
    return {key: _text(value, key) for key in value}


def _entry(value: Any) -> CatalogEntry:
    if (
        not isinstance(value, dict)
        or any(key not in value for key in _ENTRY_KEYS)
        or any(key not in _ENTRY_KEYS and key not in _OPTIONAL_ENTRY_KEYS for key in value)
    ):
        raise PackCatalogError("A catalog entry has missing or unknown fields.")
    source = _source(value["source"]) if "source" in value else None
    years, capabilities = _list(value, "revitYears", int), _list(value, "capabilities", str)
    tested = _list(value, "testedRevitYears", int) if "testedRevitYears" in value else None
    if tested is not None and (not tested or any(year not in years for year in tested)):
        raise PackCatalogError(
            "Catalog field testedRevitYears must be a non-empty subset of revitYears."
        )
    entry = CatalogEntry(
        id=_text(value, "id"),
        name=_text(value, "name"),
        version=_text(value, "version"),
        description=_text(value, "description"),
        publisher=_text(value, "publisher"),
        min_product_version=_text(value, "minProductVersion"),
        revit_years=tuple(years),
        capabilities=tuple(capabilities),
        tool_count=_number(value, "toolCount", 1, 100),
        fingerprint=_hex(value, "fingerprint"),
        download_url=_text(value, "downloadUrl"),
        sha256=_hex(value, "sha256"),
        size_bytes=_number(value, "sizeBytes", 1, PACK_MAX_BYTES),
        source=source,
        tested_revit_years=tuple(tested) if tested is not None else None,
    )
    try:
        check_pack_metadata(
            pack_id=entry.id,
            name=entry.name,
            version=entry.version,
            publisher=entry.publisher,
            description=entry.description,
            min_product_version=entry.min_product_version,
            revit_years=years,
            capabilities=capabilities,
        )
    except PackFileError as error:
        raise PackCatalogError(f"Catalog entry {entry.id!r}: {error}") from error
    check_https_url(entry.download_url)
    return entry


def parse_catalog(data: bytes) -> list[CatalogEntry]:
    """Validate a catalog document strictly. Raises PackCatalogError."""
    if len(data) > CATALOG_LIMIT:
        raise PackCatalogError("The pack catalog exceeds 2 MB.")
    try:
        root = json.loads(
            data.decode("utf-8-sig"),
            object_pairs_hook=_object_pairs,
            parse_constant=lambda name: (_ for _ in ()).throw(ValueError(name)),
        )
    except (ValueError, RecursionError) as error:
        raise PackCatalogError("The pack catalog is not valid JSON.") from error
    if (
        not isinstance(root, dict)
        or not _ROOT_KEYS <= set(root)
        or set(root) - _ROOT_KEYS - _OPTIONAL_ROOT_KEYS
        or root["format"] != CATALOG_FORMAT
        or isinstance(root["formatVersion"], bool)
        or root["formatVersion"] != CATALOG_FORMAT_VERSION
        or not isinstance(root["packs"], list)
    ):
        raise PackCatalogError(
            f"The pack catalog must be a {CATALOG_FORMAT} version 1 object with a packs array."
        )
    for key in _OPTIONAL_ROOT_KEYS & set(root):
        _text(root, key)
    if len(root["packs"]) > MAX_CATALOG_PACKS:
        raise PackCatalogError(f"The pack catalog can list at most {MAX_CATALOG_PACKS} packs.")
    entries = [_entry(item) for item in root["packs"]]
    if len({entry.id for entry in entries}) != len(entries):
        raise PackCatalogError("The pack catalog lists a pack id more than once.")
    return entries


def fetch_catalog(url: str | None = None) -> list[CatalogEntry]:
    """Download and validate the catalog. Raises PackCatalogError."""
    return parse_catalog(_download(catalog_url(url), CATALOG_LIMIT, FETCH_TIMEOUT * 4))


def find_entry(entries: list[CatalogEntry], pack_id: str) -> CatalogEntry:
    for entry in entries:
        if entry.id == pack_id:
            return entry
    raise PackCatalogError(f"The catalog does not list the pack {pack_id!r}.")


def _verify(entry: CatalogEntry, data: bytes) -> None:
    """Check size and SHA-256 first, then the pack's own fingerprints and identity."""
    if len(data) != entry.size_bytes:
        raise PackCatalogError("The downloaded pack size does not match the catalog.")
    if hashlib.sha256(data).hexdigest() != entry.sha256:
        raise PackCatalogError("The downloaded pack does not match the catalog SHA-256.")
    try:
        summary = validate_pack_file(data)
    except PackFileError as error:
        raise PackCatalogError(f"The downloaded pack is not valid: {error}") from error
    if (summary.id, summary.version, summary.fingerprint) != (
        entry.id,
        entry.version,
        entry.fingerprint,
    ):
        raise PackCatalogError(
            "The downloaded pack does not match the id, version or fingerprint listed in the catalog."
        )


def _candidate(root: Path, entry: CatalogEntry, index: int) -> Path:
    suffix = "" if index == 1 else f"-{index}"
    return root / f"{entry.id}-{entry.version}{suffix}{PACK_SUFFIX}"


def _existing(path: Path) -> bytes | None:
    """The bytes of a regular file at path, None when the name is free, empty bytes for anything else."""
    try:
        info = path.lstat()
    except FileNotFoundError:
        return None
    if not path.is_file() or path.is_symlink() or info.st_size > PACK_MAX_BYTES:
        return b""
    return path.read_bytes()


def download_catalog_pack(entry: CatalogEntry, exchange_root_path: Path | None = None) -> Path:
    """Put the verified pack file for a catalog entry into the exchange folder and return its path.

    A file already in the folder with the cataloged SHA-256 is reused without a download. A different
    file is never overwritten: the new file gets a numbered name.
    """
    if exchange_root_path is None:
        ensure_exchange_root()
        root = exchange_root()
    else:
        root = exchange_root_path
        root.mkdir(parents=True, exist_ok=True)
    taken = []
    for index in range(1, 100):
        path = _candidate(root, entry, index)
        existing = _existing(path)
        if existing is None:
            break
        if hashlib.sha256(existing).hexdigest() == entry.sha256:
            _verify(entry, existing)
            return path
        taken.append(path)
    else:
        raise PackCatalogError("The exchange folder has too many files for this pack.")
    data = _download(entry.download_url, PACK_MAX_BYTES, PACK_DOWNLOAD_DEADLINE)
    _verify(entry, data)
    while True:
        try:
            write_new_file(path, lambda output: output.write(data))
            return path
        except ValueError:
            index += 1
            if index >= 100:
                raise PackCatalogError(
                    "The exchange folder has too many files for this pack."
                ) from None
            path = _candidate(root, entry, index)


def entry_json(entry: CatalogEntry) -> dict[str, Any]:
    row: dict[str, Any] = {
        "id": entry.id,
        "name": entry.name,
        "version": entry.version,
        "description": entry.description,
        "publisher": entry.publisher,
        "capabilities": list(entry.capabilities),
        "toolCount": entry.tool_count,
        "revitYears": list(entry.revit_years),
        "minProductVersion": entry.min_product_version,
        "fingerprint": entry.fingerprint,
    }
    if entry.tested_revit_years is not None:
        row["testedRevitYears"] = list(entry.tested_revit_years)
    return row


class CatalogPackTools(PackTools):
    """Pack tools that can also list the online catalog and install from it."""

    async def catalog_download(self, pack_id: str) -> tuple[str, str]:
        """Fetch the catalog, download and verify one pack into the exchange folder."""

        def work():
            entry = find_entry(fetch_catalog(), pack_id)
            return download_catalog_pack(entry).name, entry.sha256

        try:
            return await asyncio.to_thread(work)
        except PackCatalogError as error:
            raise ToolError(str(error)) from error
        except OSError as error:
            raise ToolError(
                f"The catalog pack could not be saved to the exchange folder ({type(error).__name__})."
            ) from error

    async def installed_packs(self, pack_ids: list[str], process_id) -> dict[str, tuple]:
        """Best effort: (installed, version) per pack id. Empty when Revit is not reachable."""
        try:
            target = await self.target(process_id)
        except ToolError:
            return {}
        gate = asyncio.Semaphore(CATALOG_LOOKUP_CONCURRENCY)

        async def lookup(pack_id: str):
            async with gate:
                try:
                    result = await self.send(
                        target,
                        PACK_DESCRIBE,
                        destinationName=f"{pack_id}{PACK_SUFFIX}",
                        destinationBinding=CATALOG_LOOKUP_BINDING,
                        packId=pack_id,
                    )
                except (ToolError, RevitChannelError, OSError, TimeoutError):
                    return pack_id, (None, None)
            if result.get("success") is True:
                review = response_data(result).get("review")
                identity = review.get("identity") if isinstance(review, dict) else None
                version = identity.get("version") if isinstance(identity, dict) else None
                return pack_id, (True, version if isinstance(version, str) else None)
            text = f"{result.get('error')} {result.get('message')}".lower()
            return pack_id, ((False, None) if "not installed" in text else (None, None))

        return dict(await asyncio.gather(*(lookup(pack_id) for pack_id in pack_ids)))

    async def catalog(self, query, revit_year, process_id):
        if gate := policy_gate("catalog-packs", mutating=False):
            return gate
        try:
            url = catalog_url()
            entries = await asyncio.to_thread(fetch_catalog, url)
        except PackCatalogError as error:
            raise ToolError(str(error)) from error
        needle = query.strip().casefold() if query else ""
        matches = [
            entry
            for entry in entries
            if (revit_year is None or revit_year in entry.revit_years)
            and (
                not needle
                or any(
                    needle in text.casefold() for text in (entry.id, entry.name, entry.description)
                )
            )
        ]
        installed = await self.installed_packs(
            [entry.id for entry in matches[:CATALOG_INSTALLED_LOOKUPS]], process_id
        )
        rows = []
        for entry in matches:
            is_installed, version = installed.get(entry.id, (None, None))
            if is_installed is None:
                status = "unknown"
            elif not is_installed:
                status = "available"
            elif version is not None and compare_versions(entry.version, version) > 0:
                status = "update-available"
            else:
                status = "installed"
            rows.append(
                {
                    **entry_json(entry),
                    "installed": is_installed,
                    "installedVersion": version,
                    "status": status,
                }
            )
        return {"packs": rows, "total": len(rows), "catalogUrl": url}

    async def install(
        self,
        file,
        sha256,
        process_id,
        allow_downgrade,
        replace_modified,
        token,
        catalog_pack_id=None,
    ):
        if gate := policy_gate("install-pack"):
            return gate
        if catalog_pack_id is None:
            if file is None or sha256 is None:
                raise ToolError("Pass file with sha256, or catalog_pack_id.")
        elif file is not None or sha256 is not None:
            raise ToolError("Pass either file with sha256, or catalog_pack_id, not both.")
        else:
            file, sha256 = await self.catalog_download(catalog_pack_id)
        return await super().install(
            file, sha256, process_id, allow_downgrade, replace_modified, token
        )


def register_catalog_tools(service: CatalogPackTools, register) -> None:
    """Register revit_install_pack with the catalog source, and the catalog listing."""

    @register("Install Pack", destructive=True)
    async def revit_install_pack(
        file: str | None = None,
        sha256: Digest | None = None,
        process_id: ProcessId = None,
        allow_downgrade: bool = False,
        replace_modified: ToolNames | None = None,
        confirm_token: str | None = None,
        catalog_pack_id: PackId | None = None,
    ) -> Result:
        """Review pack install from a pack file in ~/Documents/Model MCP/Packs (or REVIT_MCP_EXCHANGE_ROOT) by name and sha256, or from the catalog by catalog_pack_id. confirm_token: shown full review and explicit yes. revit_jobs recovers jobId."""
        return await service.install(
            file,
            sha256,
            process_id,
            allow_downgrade,
            replace_modified,
            confirm_token,
            catalog_pack_id,
        )

    @register("List Catalog Packs", read_only=True)
    async def revit_catalog_packs(
        query: str | None = None,
        revit_year: int | None = None,
        process_id: ProcessId = None,
    ) -> Result:
        """List packs in the online pack catalog, not Revit categories. Installed state comes from Revit for the first 25 matches."""
        return await service.catalog(query, revit_year, process_id)
