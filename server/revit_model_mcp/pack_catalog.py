"""Pack catalog: list published packs, download one and verify it before it reaches the exchange folder.

The catalog is an index of packs. Nothing here installs a pack. A downloaded file is checked against the
catalog SHA-256 and size before it is parsed, then against its own fingerprints, and it is written to the
exchange folder only. Installation still goes through the review and confirmation of revit_install_pack.
"""

from __future__ import annotations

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

from revit_model_mcp.atomic_write import write_new_file
from revit_model_mcp.pack_contract import (
    PACK_MAX_BYTES,
    PackFileError,
    check_pack_metadata,
    validate_pack_file,
)
from revit_model_mcp.pack_transfer import PACK_SUFFIX, ensure_exchange_root, exchange_root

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
