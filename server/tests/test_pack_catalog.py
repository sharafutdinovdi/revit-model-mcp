from __future__ import annotations

import asyncio
import hashlib
import io
import json
import sys
import urllib.error
import urllib.request
from pathlib import Path

import pytest
from mcp.server.mcpserver.exceptions import ToolError
from test_pack_tools import IDENTITY, TRANSFER, artifact, digest, ok, review
from test_pack_tools import Bridge as PackBridge

from revit_model_mcp import pack_catalog, pack_contract
from revit_model_mcp import server as revit_server
from revit_model_mcp.pack_transfer import EXCHANGE_ROOT

REPOSITORY = Path(__file__).resolve().parents[2]
VECTORS = REPOSITORY / "tests" / "RevitModelMcp.Core.Tests" / "Tools" / "ExchangeVectors"
VALID = (VECTORS / "valid-v2.mcptools.json").read_bytes()
CATALOG_URL = "https://catalog.example.org/index.json"
PACK_URL = "https://catalog.example.org/studio.mcptools.json"
PACK_FILE = "studio.schedules-2.0.0-rc.1+build.007.mcptools.json"
PACK_FINGERPRINT = json.loads(VALID)["fingerprint"]


class Bridge(PackBridge):
    def __init__(self, handler):
        super().__init__(handler)
        self.service = pack_catalog.CatalogPackTools(self.execute, lambda: self)


def entry(**changes):
    value = {
        "id": "studio.schedules",
        "name": "Schedules",
        "version": "2.0.0-rc.1+build.007",
        "description": "Survey cafe schedules.",
        "publisher": "Studio",
        "minProductVersion": "2.2.0",
        "revitYears": [2022, 2026],
        "capabilities": ["read", "action"],
        "toolCount": 2,
        "fingerprint": PACK_FINGERPRINT,
        "downloadUrl": PACK_URL,
        "sha256": hashlib.sha256(VALID).hexdigest(),
        "sizeBytes": len(VALID),
    }
    return {**value, **changes}


def catalog(*entries):
    return json.dumps(
        {"format": "revit-model-mcp/pack-catalog", "formatVersion": 1, "packs": list(entries)}
    ).encode()


class Response:
    def __init__(self, data, url=None, headers=None):
        self.stream = io.BytesIO(data)
        self.url = url
        self.headers = headers or {}

    def read(self, count=-1):
        return self.stream.read(count)

    def geturl(self):
        return self.url

    def __enter__(self):
        return self

    def __exit__(self, *_):
        return False


@pytest.fixture
def network(monkeypatch):
    """Serve fixed bodies by URL and count requests; any other URL is unreachable."""
    routes: dict[str, bytes] = {}
    requests: list[str] = []

    def opener(url, timeout):
        requests.append(url)
        if url not in routes:
            raise urllib.error.URLError(OSError("offline"))
        return Response(routes[url], url)

    monkeypatch.setattr(pack_catalog, "_open", opener)
    monkeypatch.delenv(pack_catalog.CATALOG_URL_ENVIRONMENT, raising=False)
    routes.update({pack_catalog.DEFAULT_CATALOG_URL: catalog(entry()), PACK_URL: VALID})
    return routes, requests


@pytest.fixture
def exchange(tmp_path, monkeypatch):
    root = tmp_path.resolve()
    monkeypatch.setenv(EXCHANGE_ROOT, str(root))
    monkeypatch.delenv("PROGRAMDATA", raising=False)
    return root


# Pack file validation.


def test_valid_vector_recomputes_its_fingerprint():
    summary = pack_contract.validate_pack_file(VALID)
    assert summary.fingerprint == PACK_FINGERPRINT
    assert (summary.id, summary.version, summary.tool_count) == (
        "studio.schedules",
        "2.0.0-rc.1+build.007",
        2,
    )
    assert summary.capabilities == ()


def test_forged_vector_is_rejected_for_its_fingerprint():
    with pytest.raises(pack_contract.PackFileError, match="fingerprint"):
        pack_contract.validate_pack_file((VECTORS / "forged.mcptools.json").read_bytes())


def with_tests(text):
    """The vector with test cases on one tool and both fingerprints recomputed."""
    document = json.loads(VALID)
    parsed = pack_contract._parse(json.dumps(document["tools"][1]))
    member = pack_contract._seal_member(parsed) | {"tests": text}
    member["fingerprint"] = pack_contract._fingerprint(member)
    document["tools"][1] = member
    manifest = pack_contract._seal_manifest(pack_contract._parse(json.dumps(document["pack"])))
    document["fingerprint"] = pack_contract._fingerprint(
        {
            "format": pack_contract.PACK_FORMAT,
            "formatVersion": pack_contract.PACK_FORMAT_VERSION,
            "pack": manifest,
            "tools": [item["fingerprint"] for item in document["tools"]],
        }
    )
    return document


def test_test_cases_are_covered_by_the_fingerprint():
    document = with_tests('[{"name":"case"}]')
    pack_contract.validate_pack_file(json.dumps(document).encode())
    document["tools"][1]["tests"] = '[{"name":"other"}]'
    with pytest.raises(pack_contract.PackFileError, match="fingerprint"):
        pack_contract.validate_pack_file(json.dumps(document).encode())


@pytest.mark.parametrize(
    "text", ["[]", "{}", "[1]", '[{"name":" "}]', '[{"name":"a"},{"name":"a"}]']
)
def test_invalid_test_cases_are_rejected(text):
    with pytest.raises(pack_contract.PackFileError, match="case"):
        pack_contract.validate_pack_file(json.dumps(with_tests(text)).encode())


def test_v1_pack_is_rejected():
    with pytest.raises(pack_contract.PackFileError):
        pack_contract.validate_pack_file((VECTORS / "valid-v1.mcptools.json").read_bytes())


@pytest.mark.parametrize("path", sorted((REPOSITORY / "packs-gallery").glob("*/*.mcptools.json")))
def test_gallery_packs_validate(path):
    summary = pack_contract.validate_pack_file(path.read_bytes())
    assert summary.fingerprint == json.loads(path.read_bytes())["fingerprint"]


def test_tampered_member_code_is_rejected():
    document = json.loads(VALID)
    document["tools"][1]["code"] = "return 1;\n"
    with pytest.raises(pack_contract.PackFileError, match="fingerprint"):
        pack_contract.validate_pack_file(json.dumps(document).encode())


def test_tampered_manifest_is_rejected():
    document = json.loads(VALID)
    document["pack"]["name"] = "Other"
    with pytest.raises(pack_contract.PackFileError, match="fingerprint"):
        pack_contract.validate_pack_file(json.dumps(document).encode())


def test_oversized_pack_and_invalid_text_are_rejected():
    with pytest.raises(pack_contract.PackFileError, match="16 MB"):
        pack_contract.validate_pack_file(b" " * (16 * 1024 * 1024 + 1))
    with pytest.raises(pack_contract.PackFileError, match="UTF-8"):
        pack_contract.validate_pack_file(b"\xff\xfe")
    with pytest.raises(pack_contract.PackFileError):
        pack_contract.validate_pack_file(b'{"format": "x"} trailing')


def sealed(**pack_changes):
    """The vector with pack fields changed and the fingerprint recomputed."""
    document = json.loads(VALID)
    document["pack"].update(pack_changes)
    manifest = pack_contract._seal_manifest(pack_contract._parse(json.dumps(document["pack"])))
    document["fingerprint"] = pack_contract._fingerprint(
        {
            "format": pack_contract.PACK_FORMAT,
            "formatVersion": pack_contract.PACK_FORMAT_VERSION,
            "pack": manifest,
            "tools": [member["fingerprint"] for member in document["tools"]],
        }
    )
    return json.dumps(document).encode()


SOURCE = {
    "repository": "https://github.com/example/packs",
    "path": "packs/schedules",
    "commit": "a" * 40,
}


def test_capabilities_and_source_are_covered_by_the_fingerprint():
    plain = pack_contract.validate_pack_file(VALID)
    declared = pack_contract.validate_pack_file(
        sealed(capabilities=["read", "action"], source=SOURCE)
    )
    assert declared.capabilities == ("read", "action")
    assert declared.fingerprint != plain.fingerprint
    document = json.loads(sealed(capabilities=["read"]))
    document["pack"]["capabilities"] = ["read", "file-io"]
    with pytest.raises(pack_contract.PackFileError, match="fingerprint"):
        pack_contract.validate_pack_file(json.dumps(document).encode())


@pytest.mark.parametrize(
    "changes",
    [
        {"capabilities": []},
        {"capabilities": ["read", "read"]},
        {"capabilities": ["network"]},
        {"capabilities": ["read", "action", "file-io", "csharp-code", "read"]},
        {"source": {**SOURCE, "commit": "A" * 40}},
        {"source": {**SOURCE, "commit": "a" * 39}},
        {"source": {**SOURCE, "repository": "http://github.com/example/packs"}},
        {"source": {**SOURCE, "repository": "https://user:secret@github.com/example/packs"}},
        {"source": {**SOURCE, "path": "../escape"}},
        {"source": {**SOURCE, "path": "/absolute"}},
        {"source": {**SOURCE, "path": ""}},
        {"source": {"repository": SOURCE["repository"], "path": "x"}},
        {"source": {**SOURCE, "branch": "main"}},
    ],
)
def test_invalid_capabilities_and_source_are_rejected(changes):
    document = json.loads(VALID)
    document["pack"].update(changes)
    with pytest.raises(pack_contract.PackFileError):
        pack_contract.validate_pack_file(json.dumps(document).encode())


# Catalog documents.


def test_valid_catalog_is_parsed():
    entries = pack_catalog.parse_catalog(catalog(entry()))
    assert [(item.id, item.version, item.tool_count) for item in entries] == [
        ("studio.schedules", "2.0.0-rc.1+build.007", 2)
    ]
    assert entries[0].revit_years == (2022, 2026)
    assert entries[0].capabilities == ("read", "action")


def test_tested_revit_years_are_optional_and_must_be_a_subset():
    assert pack_catalog.parse_catalog(catalog(entry()))[0].tested_revit_years is None
    tested = pack_catalog.parse_catalog(catalog(entry(testedRevitYears=[2026])))[0]
    assert tested.tested_revit_years == (2026,)
    for bad in ([2030], [], [2026.5]):
        with pytest.raises(pack_catalog.PackCatalogError):
            pack_catalog.parse_catalog(catalog(entry(testedRevitYears=bad)))


def test_empty_catalog_is_valid():
    assert pack_catalog.parse_catalog(catalog()) == []


@pytest.mark.parametrize(
    "document",
    [
        b"not json",
        b'{"format": "revit-model-mcp/pack-catalog", "formatVersion": 1, "packs": [',
        b"[]",
        json.dumps({"format": "other", "formatVersion": 1, "packs": []}).encode(),
        json.dumps(
            {"format": "revit-model-mcp/pack-catalog", "formatVersion": 2, "packs": []}
        ).encode(),
        json.dumps(
            {"format": "revit-model-mcp/pack-catalog", "formatVersion": 1, "packs": [], "x": 1}
        ).encode(),
        b'{"format":"revit-model-mcp/pack-catalog","formatVersion":1,"packs":[],"packs":[]}',
    ],
)
def test_malformed_catalog_is_rejected(document):
    with pytest.raises(pack_catalog.PackCatalogError):
        pack_catalog.parse_catalog(document)


def test_oversized_catalog_is_rejected():
    with pytest.raises(pack_catalog.PackCatalogError, match="2 MB"):
        pack_catalog.parse_catalog(b" " * (2 * 1024 * 1024 + 1))


def test_catalog_with_too_many_packs_is_rejected():
    packs_list = [entry(id=f"studio.pack{index}") for index in range(501)]
    with pytest.raises(pack_catalog.PackCatalogError, match="at most 500"):
        pack_catalog.parse_catalog(catalog(*packs_list))


@pytest.mark.parametrize(
    "changes",
    [
        {"downloadUrl": "http://catalog.example.org/p.mcptools.json"},
        {"downloadUrl": "ftp://catalog.example.org/p.mcptools.json"},
        {"downloadUrl": "https://user:pass@catalog.example.org/p.mcptools.json"},
        {"downloadUrl": "https://user@catalog.example.org/p.mcptools.json"},
        {"downloadUrl": "https://catalog.example.org/p.mcptools.json#frag"},
        {"downloadUrl": "https:///p.mcptools.json"},
        {"downloadUrl": "/relative/p.mcptools.json"},
        {"sha256": "A" * 64},
        {"sha256": "a" * 63},
        {"sha256": "g" * 64},
        {"fingerprint": "f" * 65},
        {"sizeBytes": 0},
        {"sizeBytes": 16 * 1024 * 1024 + 1},
        {"sizeBytes": "12"},
        {"sizeBytes": True},
        {"toolCount": 0},
        {"id": "Studio.Schedules"},
        {"id": "noperiod"},
        {"version": "1.0"},
        {"minProductVersion": "latest"},
        {"revitYears": [2026, 2022]},
        {"revitYears": [2022.5]},
        {"capabilities": ["read", "teleport"]},
        {"capabilities": []},
        {"name": ""},
        {"description": "bad\x07control"},
    ],
)
def test_invalid_catalog_entry_is_rejected(changes):
    with pytest.raises(pack_catalog.PackCatalogError):
        pack_catalog.parse_catalog(catalog(entry(**changes)))


def test_live_catalog_shape_with_metadata_and_source_is_accepted():
    source = {"repository": "https://github.com/example/packs", "path": "packs/a.mcptools.json"}
    document = json.loads(catalog(entry(source=source)))
    document.update(catalogId="official", name="Official", updatedAt="2026-12-01T00:00:00Z")
    parsed = pack_catalog.parse_catalog(json.dumps(document).encode())
    assert parsed[0].source == source
    for bad in ({"catalogId": 1}, {"extra": "x"}):
        with pytest.raises(pack_catalog.PackCatalogError):
            pack_catalog.parse_catalog(json.dumps({**document, **bad}).encode())
    with pytest.raises(pack_catalog.PackCatalogError, match="source"):
        pack_catalog.parse_catalog(catalog(entry(source={"repository": "x"})))


LIVE_INDEX = REPOSITORY.parent / "revit-model-mcp-packs" / "index.json"


@pytest.mark.skipif(not LIVE_INDEX.is_file(), reason="packs repository is not checked out")
def test_real_packs_index_parses():
    parsed = pack_catalog.parse_catalog(LIVE_INDEX.read_bytes())
    assert parsed and all(item.source for item in parsed)


def test_unknown_and_missing_entry_keys_are_rejected():
    with pytest.raises(pack_catalog.PackCatalogError, match="missing or unknown"):
        pack_catalog.parse_catalog(catalog(entry(extra="x")))
    missing = entry()
    del missing["publisher"]
    with pytest.raises(pack_catalog.PackCatalogError, match="missing or unknown"):
        pack_catalog.parse_catalog(catalog(missing))


def test_duplicate_ids_are_rejected():
    with pytest.raises(pack_catalog.PackCatalogError, match="more than once"):
        pack_catalog.parse_catalog(catalog(entry(), entry(version="2.1.0")))


# Catalog URL and transport.


def test_catalog_url_default_and_override(monkeypatch):
    monkeypatch.delenv(pack_catalog.CATALOG_URL_ENVIRONMENT, raising=False)
    assert pack_catalog.catalog_url() == pack_catalog.DEFAULT_CATALOG_URL
    monkeypatch.setenv(pack_catalog.CATALOG_URL_ENVIRONMENT, CATALOG_URL)
    assert pack_catalog.catalog_url() == CATALOG_URL


@pytest.mark.parametrize(
    "url",
    [
        "http://catalog.example.org/index.json",
        "https://user:pass@catalog.example.org/index.json",
        "https://catalog.example.org/index.json#fragment",
        "file:///etc/passwd",
        "https://",
    ],
)
def test_unsafe_catalog_override_is_refused(monkeypatch, url):
    monkeypatch.setenv(pack_catalog.CATALOG_URL_ENVIRONMENT, url)
    with pytest.raises(pack_catalog.PackCatalogError, match="HTTPS"):
        pack_catalog.catalog_url()


def test_fetch_catalog_uses_the_override(network, monkeypatch):
    routes, requests = network
    routes[CATALOG_URL] = catalog(entry(id="other.pack"))
    monkeypatch.setenv(pack_catalog.CATALOG_URL_ENVIRONMENT, CATALOG_URL)
    assert [item.id for item in pack_catalog.fetch_catalog()] == ["other.pack"]
    assert requests == [CATALOG_URL]


def test_oversized_catalog_download_is_cut_off(network):
    routes, _ = network
    routes[pack_catalog.DEFAULT_CATALOG_URL] = b"x" * (2 * 1024 * 1024 + 1)
    with pytest.raises(pack_catalog.PackCatalogError, match="larger"):
        pack_catalog.fetch_catalog()


def test_declared_content_length_over_the_limit_is_refused(monkeypatch):
    monkeypatch.setattr(
        pack_catalog,
        "_open",
        lambda url, timeout: Response(b"{}", url, {"Content-Length": str(10 * 1024 * 1024)}),
    )
    with pytest.raises(pack_catalog.PackCatalogError, match="larger"):
        pack_catalog.fetch_catalog()


def test_offline_catalog_has_a_clear_message(network):
    routes, _ = network
    routes.clear()
    with pytest.raises(pack_catalog.PackCatalogError, match="could not be reached"):
        pack_catalog.fetch_catalog()


def test_http_errors_and_downgraded_redirects_are_refused(monkeypatch):
    def failing(url, timeout):
        raise urllib.error.HTTPError(url, 404, "Not Found", {}, None)

    monkeypatch.setattr(pack_catalog, "_open", failing)
    with pytest.raises(pack_catalog.PackCatalogError, match="HTTP 404"):
        pack_catalog.fetch_catalog()
    monkeypatch.setattr(
        pack_catalog,
        "_open",
        lambda url, timeout: Response(catalog(), "http://catalog.example.org/index.json"),
    )
    with pytest.raises(pack_catalog.PackCatalogError, match="HTTPS"):
        pack_catalog.fetch_catalog()
    handler = pack_catalog._HttpsOnlyRedirects()
    request = urllib.request.Request(CATALOG_URL)
    with pytest.raises(pack_catalog.PackCatalogError, match="HTTPS"):
        handler.redirect_request(request, None, 302, "Found", {}, "http://catalog.example.org/x")


# Downloads.


def listed(entry_value=None):
    return pack_catalog.parse_catalog(catalog(entry_value or entry()))[0]


def test_download_verifies_then_writes_the_pack(network, exchange):
    _, requests = network
    path = pack_catalog.download_catalog_pack(listed())
    assert path == exchange / PACK_FILE
    assert path.read_bytes() == VALID
    assert requests == [PACK_URL]
    assert [item.name for item in exchange.iterdir()] == [PACK_FILE]


def test_second_download_reuses_the_identical_file_without_a_request(network, exchange):
    _, requests = network
    first = pack_catalog.download_catalog_pack(listed())
    second = pack_catalog.download_catalog_pack(listed())
    assert first == second
    assert requests == [PACK_URL]


def test_sha256_mismatch_is_rejected_and_nothing_is_written(network, exchange):
    routes, _ = network
    routes[PACK_URL] = VALID.replace(b"Survey", b"Tamper")
    with pytest.raises(pack_catalog.PackCatalogError, match="SHA-256"):
        pack_catalog.download_catalog_pack(listed())
    assert list(exchange.iterdir()) == []


def test_size_mismatch_is_rejected_before_parsing(network, exchange, monkeypatch):
    def parsing(_):
        pytest.fail("A pack with the wrong size must not be parsed")

    monkeypatch.setattr(pack_catalog, "validate_pack_file", parsing)
    with pytest.raises(pack_catalog.PackCatalogError, match="size"):
        pack_catalog.download_catalog_pack(listed(entry(sizeBytes=len(VALID) + 1)))
    assert list(exchange.iterdir()) == []


def test_hash_is_checked_before_the_pack_is_parsed(network, exchange, monkeypatch):
    routes, _ = network
    routes[PACK_URL] = b"x" * len(VALID)

    def parsing(_):
        pytest.fail("A pack with the wrong hash must not be parsed")

    monkeypatch.setattr(pack_catalog, "validate_pack_file", parsing)
    with pytest.raises(pack_catalog.PackCatalogError, match="SHA-256"):
        pack_catalog.download_catalog_pack(listed())


def test_pack_with_a_forged_fingerprint_is_rejected_even_when_the_hash_matches(network, exchange):
    routes, _ = network
    forged = (VECTORS / "forged.mcptools.json").read_bytes()
    routes[PACK_URL] = forged
    value = entry(sha256=hashlib.sha256(forged).hexdigest(), sizeBytes=len(forged))
    with pytest.raises(pack_catalog.PackCatalogError, match="not valid"):
        pack_catalog.download_catalog_pack(listed(value))
    assert list(exchange.iterdir()) == []


@pytest.mark.parametrize(
    "changes", [{"id": "studio.other"}, {"version": "9.9.9"}, {"fingerprint": "e" * 64}]
)
def test_pack_identity_must_match_the_catalog(network, exchange, changes):
    with pytest.raises(pack_catalog.PackCatalogError, match="does not match the id"):
        pack_catalog.download_catalog_pack(listed(entry(**changes)))
    assert list(exchange.iterdir()) == []


def test_download_over_16_mib_is_rejected(network, exchange):
    routes, _ = network
    routes[PACK_URL] = b"\0" * (16 * 1024 * 1024 + 1)
    with pytest.raises(pack_catalog.PackCatalogError, match="larger"):
        pack_catalog.download_catalog_pack(listed())
    assert list(exchange.iterdir()) == []


def test_existing_file_with_other_bytes_is_never_overwritten(network, exchange):
    existing = exchange / PACK_FILE
    existing.write_bytes(b"someone else's file")
    path = pack_catalog.download_catalog_pack(listed())
    assert existing.read_bytes() == b"someone else's file"
    assert path.name == PACK_FILE.replace(".mcptools.json", "-2.mcptools.json")
    assert path.read_bytes() == VALID


def test_download_into_an_explicit_root(network, tmp_path):
    root = tmp_path / "custom"
    path = pack_catalog.download_catalog_pack(listed(), root)
    assert path.parent == root and path.read_bytes() == VALID


# Tools.


def install_bridge(content):
    """A workstation double for the catalog pack file, with the reviewed-file name the server stages."""

    def handle(route, payload):
        if route == "pack-stage":
            return ok(status="staged", artifact=artifact(content, PACK_FILE))
        if route == "pack-apply":
            assert payload["reviewId"] == "review" and payload["confirmToken"] == "token"
            return ok(receipt={"identity": IDENTITY}, status="installed")
        if "sha256" in payload["source"]:
            return ok(transferId=TRANSFER)
        assert payload["source"] == {"file": artifact(content, PACK_FILE)}
        return review()

    return Bridge(handle)


def test_catalog_tool_filters_by_text_and_year(network, exchange):
    routes, _ = network
    other = entry(
        id="acme.checks",
        name="Door checks",
        description="Checks fire doors",
        revitYears=[2025],
        version="1.0.0",
    )
    routes[pack_catalog.DEFAULT_CATALOG_URL] = catalog(entry(), other)
    service = Bridge(lambda *_: pytest.fail("Revit is not connected")).service
    service.host_provider = lambda: Offline()

    def run(**arguments):
        return asyncio.run(service.catalog(arguments.get("query"), arguments.get("year"), None))

    everything = run()
    assert everything["total"] == 2
    assert everything["catalogUrl"] == pack_catalog.DEFAULT_CATALOG_URL
    row = everything["packs"][0]
    assert row["id"] == "studio.schedules" and row["capabilities"] == ["read", "action"]
    assert (row["installed"], row["installedVersion"], row["status"]) == (None, None, "unknown")
    assert [item["id"] for item in run(query="FIRE")["packs"]] == ["acme.checks"]
    assert [item["id"] for item in run(query="studio.sched")["packs"]] == ["studio.schedules"]
    assert [item["id"] for item in run(year=2025)["packs"]] == ["acme.checks"]
    assert run(query="nothing like this")["packs"] == []
    assert "testedRevitYears" not in row


def test_catalog_tool_reports_tested_revit_years(network, exchange):
    routes, _ = network
    routes[pack_catalog.DEFAULT_CATALOG_URL] = catalog(entry(testedRevitYears=[2026]))
    service = Bridge(lambda *_: pytest.fail("Revit is not connected")).service
    service.host_provider = lambda: Offline()
    row = asyncio.run(service.catalog(None, None, None))["packs"][0]
    assert row["testedRevitYears"] == [2026]


class Offline:
    async def list_revit_instances(self):
        return []


def test_catalog_tool_reports_install_state_from_revit(network, exchange):
    routes, _ = network
    routes[pack_catalog.DEFAULT_CATALOG_URL] = catalog(
        entry(version="2.0.0"),
        entry(id="acme.checks", version="1.0.0", name="Checks"),
        entry(id="acme.new", version="1.0.0", name="New"),
    )

    def handle(route, payload):
        assert route == "pack-describe"
        if payload["packId"] == "acme.new":
            return {"success": False, "error": "Pack not installed."}
        version = "2.0.0" if payload["packId"] == "acme.checks" else "1.0.0"
        return ok(review={"identity": {"id": payload["packId"], "version": version}})

    result = asyncio.run(Bridge(handle).service.catalog(None, None, None))
    states = {
        item["id"]: (item["installed"], item["installedVersion"], item["status"])
        for item in result["packs"]
    }
    assert states == {
        "studio.schedules": (True, "1.0.0", "update-available"),
        "acme.checks": (True, "2.0.0", "installed"),
        "acme.new": (False, None, "available"),
    }


def test_catalog_tool_offline_message_is_a_tool_error(network, exchange):
    routes, _ = network
    routes.clear()
    with pytest.raises(ToolError, match="could not be reached"):
        asyncio.run(Bridge(lambda *_: {}).service.catalog(None, None, None))


def test_install_requires_exactly_one_source(network, exchange):
    service = Bridge(lambda *_: pytest.fail("No workstation call expected")).service
    with pytest.raises(ToolError, match="file with sha256, or catalog_pack_id"):
        asyncio.run(service.install(None, None, None, False, [], None))
    with pytest.raises(ToolError, match="file with sha256, or catalog_pack_id"):
        asyncio.run(service.install("a.mcptools.json", None, None, False, [], None))
    with pytest.raises(ToolError, match="not both"):
        asyncio.run(
            service.install("a.mcptools.json", digest(b"x"), None, False, [], None, "studio.pack")
        )
    with pytest.raises(ToolError, match="not both"):
        asyncio.run(service.install(None, digest(b"x"), None, False, [], None, "studio.pack"))


def test_catalog_install_reviews_first_and_applies_only_after_confirmation(network, exchange):
    _, requests = network
    bridge = install_bridge(VALID)
    service = bridge.service
    outcome = asyncio.run(service.install(None, None, 44, False, [], None, "studio.schedules"))
    assert outcome["data"]["confirmToken"] == "token"
    assert (exchange / PACK_FILE).read_bytes() == VALID
    assert all(route != "pack-apply" for route, _ in bridge.calls)
    assert bridge.calls[0][1]["source"] == {"sha256": hashlib.sha256(VALID).hexdigest()}
    applied = asyncio.run(service.install(None, None, None, False, [], "token", "studio.schedules"))
    assert applied["data"]["status"] == "installed"
    assert [route for route, _ in bridge.calls].count("pack-apply") == 1
    assert requests.count(PACK_URL) == 1


def test_catalog_install_confirmation_is_bound_to_the_downloaded_file(network, exchange):
    routes, _ = network
    bridge = install_bridge(VALID)
    service = bridge.service
    asyncio.run(service.install(None, None, 44, False, [], None, "studio.schedules"))
    other = VALID.replace(b"Survey", b"Tamper")
    routes[pack_catalog.DEFAULT_CATALOG_URL] = catalog(
        entry(sha256=hashlib.sha256(other).hexdigest(), sizeBytes=len(other))
    )
    routes[PACK_URL] = other
    with pytest.raises(ToolError):
        asyncio.run(service.install(None, None, None, False, [], "token", "studio.schedules"))
    assert all(route != "pack-apply" for route, _ in bridge.calls)


def test_catalog_install_download_failure_never_reaches_the_workstation(network, exchange):
    routes, _ = network
    routes[PACK_URL] = b"x" * len(VALID)
    bridge = Bridge(lambda *_: pytest.fail("No workstation call expected"))
    with pytest.raises(ToolError, match="SHA-256"):
        asyncio.run(bridge.service.install(None, None, 44, False, [], None, "studio.schedules"))
    with pytest.raises(ToolError, match="does not list"):
        asyncio.run(bridge.service.install(None, None, 44, False, [], None, "studio.missing"))
    assert bridge.calls == []


def test_catalog_tools_are_registered_for_the_server():
    tools = {tool.name: tool for tool in asyncio.run(revit_server.mcp.list_tools())}
    assert tools["revit_catalog_packs"].annotations.read_only_hint is True
    properties = tools["revit_install_pack"].input_schema["properties"]
    assert {"file", "sha256", "catalog_pack_id"} <= set(properties)
    assert tools["revit_install_pack"].input_schema.get("required", []) == []


# CLI.


def run_cli(monkeypatch, capsys, *arguments):
    monkeypatch.setattr(sys, "argv", ["revit-model-mcp", "pack", *arguments])
    with pytest.raises(SystemExit) as exit_info:
        revit_server.main()
    captured = capsys.readouterr()
    return exit_info.value.code, captured.out, captured.err


def test_pack_check_accepts_the_valid_vector(monkeypatch, capsys):
    code, out, err = run_cli(monkeypatch, capsys, "check", str(VECTORS / "valid-v2.mcptools.json"))
    assert (code, err) == (0, "")
    assert (
        out.strip()
        == f"OK studio.schedules 2.0.0-rc.1+build.007 fingerprint {PACK_FINGERPRINT} tools 2"
    )


def test_pack_check_rejects_the_forged_vector(monkeypatch, capsys):
    code, out, err = run_cli(monkeypatch, capsys, "check", str(VECTORS / "forged.mcptools.json"))
    assert code == 1 and out == ""
    assert err.startswith("error: ") and "fingerprint" in err


def test_pack_check_reports_unreadable_files_and_usage(monkeypatch, capsys, tmp_path):
    code, out, err = run_cli(monkeypatch, capsys, "check", str(tmp_path / "missing.mcptools.json"))
    assert code == 1 and out == "" and err.startswith("error: the file could not be read")
    code, out, err = run_cli(monkeypatch, capsys, "check")
    assert code == 2 and "usage:" in err
    code, out, err = run_cli(monkeypatch, capsys, "verify", "x")
    assert code == 2 and "usage:" in err


def test_pack_check_refuses_oversized_files(monkeypatch, capsys, tmp_path):
    path = tmp_path / "big.mcptools.json"
    path.write_bytes(b" " * (16 * 1024 * 1024 + 1))
    code, _, err = run_cli(monkeypatch, capsys, "check", str(path))
    assert code == 1 and "16 MB" in err
