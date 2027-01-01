import ast
import asyncio
import base64
import hashlib
import hmac
import json
import shutil
import struct
import subprocess
import threading
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs, unquote, urlsplit

import pytest

from revit_model_mcp import package_version
from revit_model_mcp import server as revit_server
from revit_model_mcp.http_host import HttpHost
from revit_model_mcp.revit_channel import (
    Job,
    ResponseTimeoutError,
    ResultExpiredError,
    RevitChannel,
    RevitChannelError,
    TransportUnavailableError,
)
from revit_model_mcp.server import create_host

PNG = b"\x89PNG\r\n\x1a\n" + b"\0\0\0\rIHDR" + struct.pack("!II", 1600, 900)


@pytest.fixture
def endpoint():
    state = {
        "status": 200,
        "polls": 0,
        "requests": [],
        "nonces": [],
        "request_headers": [],
        "payload": None,
        "forever": False,
        "proof": "good",
    }

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def reply(self, status, body, content_type="application/json", proof=None):
            if not isinstance(body, bytes):
                body = json.dumps(body).encode()
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("X-Revit-Job-Id", "job-1")
            if proof is not None:
                self.send_header("X-RevitMcp-Proof", proof)
            self.end_headers()
            self.wfile.write(body)

        def handle_request(self):
            route = urlsplit(self.path)
            # Unread request data makes Windows reset the connection on close.
            body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
            state["requests"].append((self.command, self.path, self.headers.get("Authorization")))
            state["request_headers"].append(dict(self.headers))
            if state.get("header_refusal") and route.path == state.get(
                "header_refusal_path", route.path
            ):
                status, reason = state["header_refusal"]
                return self.reply(status, {"error": reason})
            if route.path == "/health":
                encoded_nonce = self.headers.get("X-RevitMcp-Nonce")
                if encoded_nonce is not None:
                    state["nonces"].append(encoded_nonce)
                proof = None
                if encoded_nonce and state["proof"] == "good":
                    nonce = base64.urlsafe_b64decode(encoded_nonce + "==")
                    proof = (
                        base64.urlsafe_b64encode(
                            hmac.new(
                                b"test-token",
                                b"revit-model-mcp/health/v1\n" + nonce,
                                hashlib.sha256,
                            ).digest()
                        )
                        .rstrip(b"=")
                        .decode("ascii")
                    )
                elif state["proof"] == "wrong":
                    proof = "wrong-proof"
                elif state["proof"] == "known":
                    proof = "GfUwWjTyg3_Dag6VadPsgEniE7ybFFAH9msV89o4grU"
                if self.headers.get("Authorization") != "Bearer test-token" and not state.get(
                    "legacy_health"
                ):
                    return self.reply(
                        401,
                        state.get(
                            "anonymous_health", {"error": "A valid bearer token is required."}
                        ),
                        proof=proof,
                    )
                return self.reply(
                    200,
                    {
                        "ok": True,
                        "revitVersion": "2026",
                        "documentName": state.get("document_name", "Model"),
                        "processId": state.get("processId", 42),
                        "startedUtc": state.get("startedUtc", "2026-09-16T00:00:00Z"),
                        "readOnly": {
                            "enabled": True,
                            "source": "user",
                            "setBy": "ribbon",
                            "setAtUtc": "2026-10-22T12:00:00Z",
                        },
                        "addinVersion": package_version(),
                        "protocolVersion": 1,
                        "commands": [
                            "ping",
                            "document-info",
                            "documents",
                            "jobs",
                            "select",
                            "export",
                            "export-view",
                            "save-document",
                            "close-document",
                        ],
                    },
                    proof=proof,
                )
            if self.headers.get("Authorization") != "Bearer test-token":
                return self.reply(401, {"error": "unauthorized"})
            if route.path in state.get("existing_jobs", {}):
                return self.reply(200, state["existing_jobs"][route.path])
            if route.path == "/jobs" and state.get("drop_once"):
                state["drop_once"] = False
                if state.get("accept_before_drop"):
                    state["payload"] = json.loads(body)
                    state["executions"] = state.get("executions", 0) + 1
                self.close_connection = True
                return
            if state["status"] == 302:
                self.send_response(302)
                self.send_header("Location", state["redirect"])
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            if state["status"] not in (200, 202):
                if route.path == "/jobs" and state.get("accept_before_error"):
                    state["payload"] = json.loads(body)
                    state["executions"] = state.get("executions", 0) + 1
                return self.reply(state["status"], {"error": state.get("error_text", "error")})
            if self.command == "POST":
                state["payload"] = json.loads(body)
                if state["status"] == 202:
                    return self.reply(202, {"jobId": "job-1"})
            if route.path.startswith("/jobs/"):
                if self.command == "GET" and "poll_status" in state:
                    return self.reply(state["poll_status"], {"error": "error"})
                state["polls"] += 1
                if state["polls"] == 1 or state["forever"]:
                    return self.reply(202, {"jobId": "job-1"})
            if route.path.startswith("/views/"):
                assert unquote(route.path) == "/views/Plan 東京 Δ / A #1/image"
                assert parse_qs(route.query) == {
                    "pixel": ["1600"],
                    "jobId": [state.get("image_job_id", "job-1")],
                    "document": ["Model"],
                }
                return self.reply(200, PNG, "image/png")
            command = state["payload"]["command"]
            if command == "documents":
                state["documents_payload"] = state["payload"]
                data = state["documents"]
            elif command == "export-view":
                data = {"fileName": "view.png", "width": 1600, "height": 900}
            else:
                data = "pong"
            result = {"command": command, "success": True, "data": data}
            if command in {"save-document", "close-document"}:
                error = state["document_action_error"]
                result = {"command": command, "success": False, "error": error, "message": error}
            return self.reply(
                200,
                {"jobId": "job-1", "state": "done", "position": 0, "result": result},
            )

        do_GET = handle_request
        do_POST = handle_request

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    worker = threading.Thread(target=server.serve_forever, daemon=True)
    worker.start()
    try:
        yield HttpHost(f"http://127.0.0.1:{server.server_port}", "test-token"), state
    finally:
        server.shutdown()
        server.server_close()
        worker.join()


def test_health_and_instance_discovery(endpoint):
    host, state = endpoint
    health = asyncio.run(host.health())
    assert health["readOnly"] == {
        "enabled": True,
        "source": "user",
        "setBy": "ribbon",
        "setAtUtc": "2026-10-22T12:00:00Z",
    }
    assert health["addinVersion"] == package_version()
    assert health["protocolVersion"] == 1
    assert "ping" in health["commands"]
    assert health["startedUtc"] == "2026-09-16T00:00:00Z"
    instances = asyncio.run(host.list_revit_instances("mod"))
    assert instances[0]["processId"] == 42
    assert instances[0]["pluginResponding"] is True
    assert asyncio.run(host.list_revit_instances("other")) == []
    assert state["requests"] == [
        request
        for _ in range(3)
        for request in [
            ("GET", "/health", None),
            ("GET", "/health", "Bearer test-token"),
        ]
    ]
    assert len(set(state["nonces"])) == 3


def test_job_round_trip(endpoint):
    host, state = endpoint
    result = asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert result["data"] == "pong"
    assert result["addinVersion"] == package_version()
    assert state["payload"]["command"] == "ping"
    assert len(state["payload"]["correlationId"]) == 32
    assert len(state["payload"]["jobId"]) == 32
    assert len(state["payload"]["clientId"]) == 32
    assert state["payload"]["clientName"] == "unknown"
    assert state["requests"] == [
        ("GET", "/health", None),
        ("GET", "/health", "Bearer test-token"),
        ("GET", "/health", None),
        ("GET", "/health", "Bearer test-token"),
        ("POST", "/jobs?timeout=0", "Bearer test-token"),
    ]
    assert all(nonce is not None for nonce in state["nonces"])
    assert state["nonces"][0] != state["nonces"][1]
    assert state["payload"]["targetProcessId"] == 42


def test_http_answers_have_no_broken_unicode(endpoint):
    host, state = endpoint
    state["document_name"] = "Tower \ud800"
    state["documents"] = [{"title": "Tower \ud800"}]
    assert asyncio.run(host.list_revit_instances())[0]["documentTitle"] == "Tower \ufffd"
    job = Job("documents", {"command": "documents"})
    result = asyncio.run(RevitChannel(host).execute(job))
    assert result["data"] == [{"title": "Tower \ufffd"}]


@pytest.mark.parametrize(
    "status, message", [(401, "bearer token"), (429, "queue is full"), (403, "read-only mode")]
)
def test_http_errors(endpoint, status, message):
    host, state = endpoint
    state["status"] = status
    with pytest.raises(RevitChannelError, match=message):
        asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert len(state["requests"]) == 5


def test_policy_refusal_text_survives_the_http_403(endpoint):
    host, state = endpoint
    state["status"] = 403
    state["error_text"] = "Blocked by organization policy: the tool 'delete' is denied."
    with pytest.raises(RevitChannelError, match="the tool 'delete' is denied") as error:
        asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert "read-only" not in str(error.value)


def test_wrong_token(endpoint):
    host, _ = endpoint
    host.token = "wrong"
    with pytest.raises(RevitChannelError, match="REVIT_MCP_TOKEN") as error:
        asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert "did not prove the add-in token" in str(error.value)


@pytest.mark.parametrize("proof", ["missing", "wrong"])
def test_unproved_endpoint_never_receives_authorization(endpoint, proof):
    host, state = endpoint
    state["proof"] = proof

    for _ in range(2):
        with pytest.raises(RevitChannelError, match="Update the add-in, or another process"):
            asyncio.run(RevitChannel(host).execute(Job.ping()))

    assert state["requests"] == [("GET", "/health", None)] * 2
    assert state["nonces"][0] != state["nonces"][1]


def test_health_proof_known_answer(endpoint, monkeypatch):
    host, state = endpoint
    monkeypatch.setattr("revit_model_mcp.http_host.os.urandom", lambda size: bytes(range(size)))
    state["proof"] = "known"

    assert asyncio.run(host.health())["ok"] is True
    assert state["nonces"] == ["AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8"]


def test_later_job_rejects_endpoint_without_proof(endpoint):
    host, state = endpoint
    assert asyncio.run(RevitChannel(host).execute(Job.ping()))["data"] == "pong"
    previous_nonces = set(state["nonces"])
    previous_requests = len(state["requests"])
    state["proof"] = "missing"

    with pytest.raises(RevitChannelError, match="did not prove the add-in token"):
        asyncio.run(RevitChannel(host).execute(Job.ping()))

    assert state["requests"][previous_requests:] == [("GET", "/health", None)]
    assert state["nonces"][-1] not in previous_nonces


def test_http_401_requires_fresh_proof(endpoint):
    host, state = endpoint
    state["status"] = 401
    with pytest.raises(RevitChannelError, match="bearer token"):
        asyncio.run(RevitChannel(host).execute(Job.ping()))

    state["status"] = 200
    assert asyncio.run(RevitChannel(host).execute(Job.ping()))["data"] == "pong"
    assert len(set(state["nonces"])) == 4


def test_connection_error_requires_fresh_proof(endpoint):
    host, state = endpoint
    state["drop_once"] = True
    with pytest.raises(TransportUnavailableError, match="not reachable"):
        asyncio.run(RevitChannel(host).execute(Job.ping()))

    assert asyncio.run(RevitChannel(host).execute(Job.ping()))["data"] == "pong"
    assert len(set(state["nonces"])) == 4


def test_pending_job_polls_without_resubmitting(endpoint):
    host, state = endpoint
    state["status"] = 202
    result = asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert result["data"] == "pong"
    assert state["polls"] == 2
    assert sum(method == "POST" for method, _, _ in state["requests"]) == 1


def test_timeout_keeps_late_job_id(endpoint):
    host, state = endpoint
    state.update(status=202, forever=True)
    with patch.object(HttpHost, "fetch_job", side_effect=RevitChannelError("Unknown.")):
        with pytest.raises(ResponseTimeoutError, match="/jobs/job-1"):
            asyncio.run(RevitChannel(host).execute(Job.ping(), timeout_seconds=0.1))
    assert sum(method == "POST" for method, _, _ in state["requests"]) == 1


def test_timeout_of_a_running_job_returns_a_receipt(endpoint):
    host, state = endpoint
    state.update(status=202, forever=True)
    result = asyncio.run(RevitChannel(host).execute(Job.ping(), timeout_seconds=0.1))
    assert result["status"] == "running"
    assert result["jobId"] == state["payload"]["jobId"]
    assert sum(method == "POST" for method, _, _ in state["requests"]) == 1


def test_image_of_a_late_export_is_downloaded_only_by_the_server_that_asked(endpoint, tmp_path):
    host, state = endpoint
    target = tmp_path / "late.png"
    state.update(status=202, forever=True)
    channel = RevitChannel(host)
    job = Job.export_view("Plan 東京 Δ / A #1", output_path=str(target)).for_document("Model")
    receipt = asyncio.run(channel.execute(job, timeout_seconds=0.1))
    job_id = receipt["jobId"]
    state["image_job_id"] = job_id
    state["forever"] = False
    fetch = Job("jobs", {"command": "jobs", "fetchJobId": job_id, "waitSeconds": 0})

    result = asyncio.run(channel.execute(fetch))
    assert result["data"]["localPath"] == str(target)
    assert target.read_bytes() == PNG

    other = HttpHost(host.host, "test-token")
    result = asyncio.run(RevitChannel(other).execute(fetch))
    assert "localPath" not in result["data"]
    assert "Export the view again" in result["skipped"][0]["reason"]


def test_image_download_round_trips_non_ascii_mixed_scripts_and_preserves_metadata(
    endpoint, tmp_path
):
    host, state = endpoint
    target = tmp_path / "image.png"
    job = Job.export_view("Plan 東京 Δ / A #1", output_path=str(target)).for_document("Model")
    result = asyncio.run(RevitChannel(host).execute(job))
    assert target.read_bytes() == PNG
    assert result["data"]["width"] == 1600
    assert result["data"]["localPath"] == str(target)
    assert len(state["requests"]) == 6
    with pytest.raises(RevitChannelError, match="already exists"):
        asyncio.run(RevitChannel(host).execute(job))
    assert target.read_bytes() == PNG


def test_connection_refused():
    server = ThreadingHTTPServer(("127.0.0.1", 0), BaseHTTPRequestHandler)
    port = server.server_port
    server.server_close()
    with pytest.raises(
        TransportUnavailableError,
        match="Revit endpoint not reachable at .*is Revit running with the add-in",
    ):
        asyncio.run(HttpHost(f"http://127.0.0.1:{port}").health())


def test_host_selection_and_token_override(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_TOKEN", "environment-token")
    assert create_host("http://127.0.0.1:53110").token == "environment-token"
    assert create_host("https://example.com/revit", "explicit-token").token == "explicit-token"
    assert create_host("local").local is True
    assert create_host("ssh:revit-host").host == "revit-host"


@pytest.mark.parametrize(
    "url", ["http://user:secret@host", "http://host?token=secret", "http://host#secret"]
)
def test_credentials_are_not_allowed_in_urls(url):
    with pytest.raises(ValueError, match="without credentials"):
        HttpHost(url)


def test_missing_token_does_not_submit(endpoint):
    host, state = endpoint
    host.token = ""
    with pytest.raises(RevitChannelError, match="Set REVIT_MCP_TOKEN"):
        asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert state["requests"] == [("GET", "/health", None)]


def test_redirect_does_not_forward_token(endpoint):
    host, state = endpoint
    state.update(status=302, redirect=host.host + "/health")
    with pytest.raises(RevitChannelError, match="HTTP 302"):
        asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert len(state["requests"]) == 5


REPOSITORY = Path(__file__).resolve().parents[2]


def run_powershell(script):
    executable = shutil.which("pwsh")
    if not executable:
        pytest.skip("PowerShell 7 is required for add-in and installer regression checks")
    result = subprocess.run(
        [executable, "-NoProfile", "-NonInteractive", "-Command", script],
        cwd=REPOSITORY,
        capture_output=True,
        text=True,
    )
    assert result.returncode == 0, result.stdout + result.stderr


def test_addin_http_settings_default_and_opt_in():
    run_powershell(
        r"""
$ErrorActionPreference = 'Stop'
$source = Get-Content src/RevitModelMcp.Addin/Control/HttpChannel.cs -Raw
$imports = @"
#nullable enable
using System; using System.IO; using System.Linq; using System.Collections.Generic;
using System.Runtime.Serialization; using System.Runtime.Serialization.Json;
using System.Security.AccessControl; using System.Security.Cryptography;
using System.Security.Principal; using System.Net; using System.Text;
"@
$limits = Get-Content src/RevitModelMcp.Core/Control/HttpLimits.cs -Raw
$limits = $limits.Replace('namespace RevitModelMcp.Core.Control;', '')
$bom = Get-Content src/RevitModelMcp.Core/Control/Utf8Bom.cs -Raw
$bom = $bom.Replace('namespace RevitModelMcp.Core.Control;', '')
$source = $imports + $source.Substring($source.IndexOf('[DataContract]')) + $limits + $bom
Add-Type -TypeDefinition $source.Replace('internal sealed record', 'public sealed record')
if ([HttpSettings]::new().HttpEnabled) { throw 'Constructor enables HTTP by default' }
$serializer = [Runtime.Serialization.Json.DataContractJsonSerializer]::new([HttpSettings])
foreach ($json in '{}', '{"httpEnabled":false}', '{"httpEnabled":true}') {
    $stream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($json))
    try { $settings = $serializer.ReadObject($stream) } finally { $stream.Dispose() }
    if ($settings.HttpEnabled -ne ($json -eq '{"httpEnabled":true}')) {
        throw "Wrong stored HTTP value for $json"
    }
    if ($settings.HttpPort -ne 53110 -or $settings.HttpBind -ne '127.0.0.1') {
        throw 'Bind or port default changed'
    }
    if ($settings.MaxStoredResponses -ne 256 -or $settings.MaxStoredBytes -ne 67108864 -or
        $settings.RequestReadTimeoutSeconds -ne 30 -or $settings.ShutdownDrainSeconds -ne 5) {
        throw 'HTTP limits defaults changed'
    }
}
# Load applies protected Windows file ACLs; exercise it on Windows only.
if ($env:OS -eq 'Windows_NT') {
    $directory = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
    try {
        foreach ($name in 'HTTP_ENABLED', 'HTTP_BIND', 'HTTP_PORT', 'TOKEN') {
            [Environment]::SetEnvironmentVariable("REVIT_MCP_$name", $null)
        }
        if ([HttpSettings]::Load($directory).HttpEnabled) { throw 'First load enabled HTTP' }
        $env:REVIT_MCP_HTTP_ENABLED = '1'
        $env:REVIT_MCP_HTTP_PORT = '53112'
        $env:REVIT_MCP_HTTP_BIND = '127.0.0.2'
        $env:REVIT_MCP_TOKEN = 'test-override-token-0123456789abcdef'
        $settings = [HttpSettings]::Load($directory)
        $settings.ApplyHttpOverrides()
        if (!$settings.HttpEnabled -or $settings.HttpPort -ne 53112 -or
            $settings.HttpBind -ne '127.0.0.2' -or $settings.Token -ne 'test-override-token-0123456789abcdef') {
            throw 'Environment overrides were not applied'
        }
        $path = Join-Path $directory 'settings.json'
        $stored = Get-Content $path -Raw | ConvertFrom-Json
        if ($stored.httpEnabled) { throw 'Environment override persisted' }
        $stored.httpEnabled = $true
        $stored | ConvertTo-Json | Set-Content $path
        $env:REVIT_MCP_HTTP_ENABLED = $null
        if (![HttpSettings]::Load($directory).HttpEnabled) { throw 'Stored opt-in lost' }
        $env:REVIT_MCP_HTTP_ENABLED = '0'
        $settings = [HttpSettings]::Load($directory)
        $settings.ApplyHttpOverrides()
        if ($settings.HttpEnabled) { throw 'Disable override ignored' }
        $env:REVIT_MCP_HTTP_ENABLED = '1'
        $settings = [HttpSettings]::Load($directory)
        $settings.ApplyHttpOverrides($false)
        if ($settings.HttpEnabled) { throw 'Policy did not win over the environment' }
    }
    finally { Remove-Item $directory -Recurse -Force }
}
"""
    )


def test_script_http_url_acl_opt_in_and_ownership():
    run_powershell(
        r"""
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PWD 'install.ps1'), [ref]$null, [ref]$null)
$ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst]
}, $false) | ForEach-Object { Invoke-Expression $_.Extent.Text }
function Get-HttpIdentity { return @{ Elevated = $true; Account = 'test-user' } }
function Join-Path($Path, $ChildPath) {
    if ($ChildPath -eq 'System32\netsh.exe') { return 'Invoke-TestNetsh' }
    Microsoft.PowerShell.Management\Join-Path $Path $ChildPath
}
$calls = [Collections.Generic.List[string]]::new()
$script:exists = $false
$script:failAdd = $false
function Invoke-TestNetsh {
    $calls.Add(($args -join ' '))
    $global:LASTEXITCODE = 0
    switch ($args[1]) {
        'show' { if (!$script:exists) { $global:LASTEXITCODE = 1 } }
        'add' {
            if ($script:failAdd) { $global:LASTEXITCODE = 1 }
            else { $script:exists = $true }
        }
        'delete' { $script:exists = $false }
    }
}
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$env:APPDATA = $root
$env:SystemRoot = $root
$addins = Join-Path $root 'Autodesk\Revit\Addins'
$InstallRoot = $addins
$marker = Join-Path $addins 'RevitModelMcp-http-urlacl.txt'
New-Item $addins -ItemType Directory -Force | Out-Null
try {
    $EnableHttp = $false; $Uninstall = $false; $HttpBind = '127.0.0.1'; $HttpPort = 53112
    Update-HttpUrlAcl
    $Uninstall = $true
    Update-HttpUrlAcl
    if ($calls.Count) { throw 'Default install/uninstall invoked netsh' }
    $Uninstall = $false; $EnableHttp = $true; $script:exists = $true
    Update-HttpUrlAcl
    if (Test-Path $marker) { throw 'Claimed an existing reservation' }
    $script:exists = $false; $script:failAdd = $true
    Update-HttpUrlAcl
    if (Test-Path $marker) { throw 'Claimed a failed reservation' }
    $script:failAdd = $false
    Update-HttpUrlAcl
    if ((Get-Content $marker -Raw).Trim() -ne 'http://127.0.0.1:53112/') {
        throw 'Wrong ownership prefix'
    }
    $year = Join-Path $addins '2026'
    New-Item $year -ItemType Directory | Out-Null
    $manifest = Join-Path $year 'RevitModelMcp.addin'
    Set-Content $manifest 'installed'
    $Uninstall = $true; $EnableHttp = $false; $HttpPort = 53110
    $before = $calls.Count
    Update-HttpUrlAcl
    if ($calls.Count -ne $before) { throw 'Deleted ACL while another year is installed' }
    Remove-Item $manifest
    Update-HttpUrlAcl
    if ($calls[$calls.Count - 1] -ne 'http delete urlacl url=http://127.0.0.1:53112/') {
        throw 'Did not remove exactly the owned prefix'
    }
    if (Test-Path $marker) { throw 'Ownership record not removed' }
    $Uninstall = $false; $EnableHttp = $true; $HttpBind = '0.0.0.0'
    Update-HttpUrlAcl
    if ((Get-Content $marker -Raw).Trim() -ne 'http://+:53110/') {
        throw 'Wildcard bind was not mapped to the listener prefix'
    }
}
finally { Remove-Item $root -Recurse -Force }
"""
    )


def test_script_install_manifest_settings_follow_revit_year():
    run_powershell(
        r"""
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PWD 'install.ps1'), [ref]$null, [ref]$null)
$ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst]
}, $false) | ForEach-Object { Invoke-Expression $_.Extent.Text }
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$env:APPDATA = $root
$InstallRoot = Join-Path $env:APPDATA 'Autodesk\Revit\Addins'
$SignThumbprint = $null
try {
    foreach ($year in '2024', '2026') {
        $payload = Join-Path $root "payload-$year"
        $folder = Join-Path $payload 'RevitModelMcp'
        New-Item $folder -ItemType Directory -Force | Out-Null
        Set-Content (Join-Path $folder 'RevitModelMcp.dll') 'test'
        Copy-Item 'src/RevitModelMcp.Addin/RevitModelMcp.addin' $payload
        Install-Year $year $payload
        $path = Join-Path $root "Autodesk/Revit/Addins/$year/RevitModelMcp.addin"
        [xml]$manifest = Get-Content $path
        $settings = $manifest.SelectSingleNode('/RevitAddIns/ManifestSettings')
        if (($year -eq '2026') -ne ($null -ne $settings)) {
            throw "Wrong ManifestSettings for Revit $year"
        }
    }
}
finally { Remove-Item $root -Recurse -Force }
"""
    )


def test_script_release_payload_checksums():
    run_powershell(
        r"""
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PWD 'install.ps1'), [ref]$null, [ref]$null)
$ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst]
}, $false) | ForEach-Object { Invoke-Expression $_.Extent.Text }
function Invoke-WebRequest {
    param($Uri, $Headers, $OutFile, [switch]$UseBasicParsing)
    if ($Uri -like '*/SHA256SUMS.txt') {
        if ($script:case -eq 'old404' -or $script:case -eq 'new404') {
            throw [Net.Http.HttpRequestException]::new('Not found', $null, [Net.HttpStatusCode]::NotFound)
        }
        $asset = "revit-model-mcp-addin-$releaseVersion-R26.zip"
        $hash = (Get-FileHash (Join-Path $tempRoot $asset) -Algorithm SHA256).Hash
        if ($script:case -eq 'mismatch') { $hash = '0' * 64 }
        if ($script:case -eq 'missingEntry') { $asset = 'another.zip' }
        Set-Content -LiteralPath $OutFile -Value "$hash  $asset"
    }
    else { Set-Content -LiteralPath $OutFile -Value 'payload' }
}
function Expand-Archive {
    param($LiteralPath, $DestinationPath)
    $folder = Join-Path $DestinationPath 'RevitModelMcp'
    New-Item $folder -ItemType Directory | Out-Null
    Set-Content (Join-Path $folder 'RevitModelMcp.dll') 'dll'
    Set-Content (Join-Path $DestinationPath 'RevitModelMcp.addin') '<RevitAddIns><AddIn><Assembly>x</Assembly></AddIn></RevitAddIns>'
}
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
New-Item $root -ItemType Directory | Out-Null
try {
    $Source = 'Release'; $headers = @{}
    foreach ($case in 'match', 'mismatch', 'missingEntry', 'old404', 'new404', 'oldAbsent', 'newAbsent') {
        $script:case = $case
        $releaseVersion = if ($case -like 'old*') { '0.2.0' } else { '0.3.0' }
        $releaseTag = "v$releaseVersion"
        $tempRoot = Join-Path $root $case
        New-Item $tempRoot -ItemType Directory | Out-Null
        $script:checksums = $null
        $script:releaseAssets = @("revit-model-mcp-addin-$releaseVersion-R26.zip")
        if ($case -notin 'oldAbsent', 'newAbsent') { $script:releaseAssets += 'SHA256SUMS.txt' }
        $failed = $false
        try { $output = Get-Payload '2026' 3>&1 6>&1 | Out-String }
        catch {
            $failed = $true
            $output = $_.Exception.Message
        }
        if ($case -in 'match', 'old404', 'oldAbsent') {
            if ($failed) { throw "$case failed: $output" }
            if ($case -like 'old*' -and $output -notmatch 'predates checksums') {
                throw "$case did not warn about missing checksums"
            }
            if ($case -eq 'match' -and @($output -split "`n" | Where-Object {
                $_.Trim() -eq "Verified SHA256 of revit-model-mcp-addin-$releaseVersion-R26.zip."
            }).Count -ne 1) { throw "Checksum verification was not reported once: $output" }
        }
        elseif (!$failed) { throw "$case accepted an invalid checksum" }
        elseif ($case -eq 'mismatch' -and $output -notmatch 'SHA256 mismatch') {
            throw "Mismatch did not report the hash: $output"
        }
        elseif ($case -eq 'missingEntry' -and $output -notmatch 'Expected one SHA256 checksum') {
            throw "Missing entry was not reported: $output"
        }
        elseif ($case -eq 'newAbsent' -and $output -notmatch 'Choose version 0.3.0 or later') {
            throw "Missing checksum file was not reported: $output"
        }
        elseif ($case -eq 'new404' -and $output -notmatch 'Not found') {
            throw "Missing checksum download was not reported: $output"
        }
    }
}
finally { Remove-Item $root -Recurse -Force }
"""
    )


@pytest.mark.parametrize("changed", [{"processId": 84}, {"startedUtc": "2026-09-16T01:00:00Z"}])
def test_endpoint_identity_change_rejected_before_post(endpoint, changed):
    host, state = endpoint

    async def submit():
        selected, job = await host.select_job(Job.ping())
        state.update(changed)
        await selected.prepare_job("unused.tmp", job.to_json(), job.command)

    with pytest.raises(RevitChannelError, match="identity changed"):
        asyncio.run(submit())
    assert all(method == "GET" for method, _, _ in state["requests"])


def test_http_action_keeps_inactive_document_address(endpoint):
    host, state = endpoint
    job = Job("select", {"command": "select", "targetDocument": "Inactive", "elementIds": [1]})
    asyncio.run(RevitChannel(host).execute(job))
    assert state["payload"]["targetDocument"] == "Inactive"
    assert state["payload"]["targetProcessId"] == 42


@pytest.mark.parametrize("command", ["ping", "document-info"])
@pytest.mark.parametrize("process_id", [None, 42])
@pytest.mark.parametrize("document", ["doc:" + "a" * 32, "Inactive", "C:/Models/Inactive.rvt"])
def test_http_reads_defer_document_resolution_to_addin(endpoint, command, process_id, document):
    host, state = endpoint
    job = Job(command, {"command": command}).for_document(document).for_process(process_id)

    result = asyncio.run(RevitChannel(host).execute(job))

    assert result["success"] is True
    assert state["payload"]["targetDocument"] == document
    assert state["payload"]["targetProcessId"] == 42
    assert state["requests"][-1] == (
        "POST",
        "/jobs?timeout=0",
        "Bearer test-token",
    )
    assert job.payload.get("targetProcessId") == process_id
    assert job.payload["targetDocument"] == document


@pytest.mark.parametrize(
    ("tool", "arguments", "command"),
    [
        ("revit_document_info", {}, "document-info"),
        ("revit_select", {"element_ids": [1]}, "select"),
        ("revit_jobs", {}, "jobs"),
    ],
)
@pytest.mark.parametrize("background_matches", [False, True])
def test_http_active_selector_checks_background_documents(
    endpoint, monkeypatch, tool, arguments, command, background_matches
):
    host, state = endpoint
    monkeypatch.setattr(revit_server, "host", host)
    monkeypatch.setattr(revit_server, "channel", RevitChannel(host))
    state["documents"] = [
        {"title": "Front", "path": r"C:\Models\Front.rvt", "isActive": True},
        {
            "title": "Annex",
            "path": r"C:\Models\Active Annex.rvt" if background_matches else r"C:\Models\Annex.rvt",
            "isActive": False,
        },
    ]
    result = asyncio.run(revit_server.mcp.call_tool(tool, {**arguments, "document": " AcTiVe "}))

    assert result.structured_content["success"] is True
    assert state["documents_payload"]["includeLinked"] is True
    assert state["payload"]["command"] == command
    assert "targetDocument" not in state["documents_payload"]
    if background_matches:
        assert state["payload"]["targetDocument"] == "AcTiVe"
    else:
        assert "targetDocument" not in state["payload"]


@pytest.mark.parametrize("command", ["save-document", "close-document"])
@pytest.mark.parametrize(
    ("document", "matches", "error"),
    [
        (" AcTiVe ", False, "document is required."),
        (None, False, "document is required."),
        ("active", True, "document is required."),
        ("active", False, "read-only mode"),
    ],
)
def test_http_required_document_error(endpoint, monkeypatch, command, document, matches, error):
    host, state = endpoint
    channel = RevitChannel(host)
    monkeypatch.setattr(revit_server, "host", host)
    monkeypatch.setattr(revit_server, "channel", channel)
    state["documents"] = [{"title": "active", "isActive": False}] if matches else []
    state["document_action_error"] = error
    expected = error
    if not matches and document and error == "document is required.":
        expected = (
            'This tool requires an exact document. "active" is accepted only when document may be '
            "omitted. Call revit_documents and pass the document ID."
        )

    async def call():
        if document is None:
            return await channel.execute(Job(command, {"command": command}))
        tool = f"revit_{command.replace('-', '_')}"
        result = await revit_server.mcp.call_tool(tool, {"document": document})
        return result.structured_content

    result = asyncio.run(call())
    assert result["error"] == result["message"] == expected
    assert state["payload"].get("targetDocument") == (document if matches else None)


def test_http_document_id_does_not_override_explicit_process(endpoint):
    host, state = endpoint
    job = Job.ping().for_document("doc:" + "a" * 32).for_process(84)

    with pytest.raises(RevitChannelError, match="explicitly selected Revit process"):
        asyncio.run(RevitChannel(host).execute(job))

    assert state["payload"] is None
    assert state["requests"] == [
        ("GET", "/health", None),
        ("GET", "/health", "Bearer test-token"),
    ]


@pytest.mark.parametrize(
    ("tool", "method", "suffix", "expected"),
    [
        ("revit_jobs", "GET", "", {"command": "export", "success": True, "data": {}}),
        ("revit_cancel_job", "POST", "/cancel", {"cancelled": True}),
    ],
)
@pytest.mark.parametrize("document_name", ["Model", "Active Campus"])
def test_http_active_selector_does_not_submit_a_job_for_existing_job_id(
    endpoint, monkeypatch, tool, method, suffix, expected, document_name
):
    host, state = endpoint
    state["document_name"] = document_name
    monkeypatch.setattr(revit_server, "host", host)
    monkeypatch.setattr(revit_server, "channel", RevitChannel(host))
    job_id = "a" * 32
    path = f"/jobs/{job_id}{suffix}"
    state["existing_jobs"] = {path: {"result": expected} if method == "GET" else expected}

    arguments = {"job_id": job_id, "document": " AcTiVe "}
    result = asyncio.run(revit_server.mcp.call_tool(tool, arguments))

    assert all(result.structured_content[key] == value for key, value in expected.items())
    assert [request for request in state["requests"] if request[1] != "/health"] == [
        (method, path, "Bearer test-token")
    ]


def test_http_action_fetch_and_cancel_do_not_submit_a_new_job():
    from unittest.mock import AsyncMock

    async def check():
        host = HttpHost("http://127.0.0.1:53110", token="test-token")
        final = {"command": "export", "success": True, "data": {"files": ["a.ifc"]}}
        host._request = AsyncMock(
            side_effect=[
                (200, json.dumps({"result": final}).encode(), {}),
                (200, b'{"cancelled":true}', {}),
            ]
        )
        assert await host.fetch_job("a" * 32) == final
        assert (await host.cancel_job("a" * 32))["cancelled"] is True
        assert host._request.await_args_list[0].args[:2] == ("GET", "/jobs/" + "a" * 32)
        assert host._request.await_args_list[1].args[:2] == (
            "POST",
            "/jobs/" + "a" * 32 + "/cancel",
        )

    asyncio.run(check())


@pytest.mark.parametrize("command", ["ping", "export"])
def test_expired_poll_is_not_retried(endpoint, command):
    host, state = endpoint
    state.update(status=202, poll_status=410)
    job = Job.ping() if command == "ping" else Job(command, {"command": command})
    with pytest.raises(ResultExpiredError, match="Do not retry"):
        asyncio.run(RevitChannel(host).execute(job))
    polls = [
        request
        for request in state["requests"]
        if request[0] == "GET" and request[1].startswith("/jobs/")
    ]
    assert len(polls) == 1


def test_fetch_expired_job(endpoint):
    host, state = endpoint
    state["poll_status"] = 410
    with pytest.raises(ResultExpiredError, match="Do not retry"):
        asyncio.run(host.fetch_job("0" * 32))


@pytest.mark.parametrize(
    ("status", "message"),
    [
        (408, "Revit timed out waiting for the request body; retry the request."),
        (413, "The job is larger than the 1 MiB limit."),
    ],
)
def test_request_body_errors(endpoint, status, message):
    host, state = endpoint
    state["status"] = status
    with pytest.raises(RevitChannelError) as error:
        asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert str(error.value) == message
    assert state["requests"][-1][0] == "POST"
    assert state["requests"][-1][1].startswith("/jobs?")


def test_http_503_points_to_listener_diagnostics(endpoint):
    host, state = endpoint
    state["status"] = 503
    with pytest.raises(TransportUnavailableError) as captured:
        asyncio.run(RevitChannel(host).execute(Job.ping()))
    message = str(captured.value)
    assert "Revit endpoint returned HTTP 503:" in message
    assert "HTTP.sys has no working listener for this URL" in message
    assert "revit_ping over the local transport" in message
    assert "httpListener" in message
    assert "netsh http show urlacl" in message
    assert "netsh http show servicestate" in message
    assert "docs/transport.md" in message


@pytest.mark.parametrize("status", [400, 401, 403, 408, 413, 415, 429, 503])
def test_documented_submission_refusals_are_pre_acceptance(endpoint, status):
    host, state = endpoint
    state["status"] = status
    with pytest.raises(RevitChannelError) as captured:
        asyncio.run(
            host.prepare_job("job.tmp", '{"command":"export","jobId":"' + "a" * 32 + '"}', "export")
        )
    assert captured.value.before_send is True
    assert state["payload"] is None


@pytest.mark.parametrize("status", [404, 409, 410, 500, 502, 504, 599])
def test_ambiguous_submission_error_preserves_action_id_and_never_resubmits(endpoint, status):
    host, state = endpoint
    state["status"] = status
    state["accept_before_error"] = True
    result = asyncio.run(RevitChannel(host).execute(Job("export", {"command": "export"})))
    assert result["errorCode"] == "outcome_unknown"
    assert result["jobId"] == state["payload"]["jobId"]
    assert result["retryable"] is False
    assert f"call revit_jobs with job_id {result['jobId']}" in result["error"]
    assert "Inspect" in result["error"]
    assert state["executions"] == 1
    assert any(
        method == "GET" and path == "/jobs/" + result["jobId"]
        for method, path, _ in state["requests"]
    )


def test_unreachable_endpoint_points_to_heartbeat_listener_reason():
    server = ThreadingHTTPServer(("127.0.0.1", 0), BaseHTTPRequestHandler)
    port = server.server_port
    server.server_close()
    host = HttpHost(f"http://127.0.0.1:{port}", "test-token")
    with pytest.raises(RevitChannelError) as captured:
        asyncio.run(host.health())
    assert "HTTP is disabled or failed" in str(captured.value)
    assert "revit_ping over the local transport shows the reason in httpListener" in str(
        captured.value
    )


def test_http_read_only_action_returns_refusal(endpoint):
    host, state = endpoint
    state["status"] = 403
    assert asyncio.run(RevitChannel(host).execute(Job("select", {"command": "select"}))) == {
        "success": False,
        "command": "select",
        "error": "read-only mode",
        "errorCode": "read_only",
        "processId": 42,
        "revitVersion": "2026",
    }
    assert any(
        method == "POST" and path.startswith("/jobs") for method, path, _ in state["requests"]
    )


def test_http_read_only_cancel_returns_refusal(endpoint):
    host, state = endpoint
    state["status"] = 403
    job = Job("jobs", {"command": "jobs", "fetchJobId": "a" * 32, "requestCancellation": True})
    assert asyncio.run(RevitChannel(host).execute(job)) == {
        "success": False,
        "command": "jobs",
        "error": "read-only mode",
        "errorCode": "read_only",
        "processId": 42,
        "revitVersion": "2026",
    }
    assert any(
        method == "POST" and path == "/jobs/" + "a" * 32 + "/cancel"
        for method, path, _ in state["requests"]
    )


POLICY_READ_ONLY_TEXT = "Blocked by organization policy: the workstation is read-only."


def test_http_policy_read_only_action_keeps_the_organization_text(endpoint):
    host, state = endpoint
    state["status"] = 403
    state["error_text"] = POLICY_READ_ONLY_TEXT
    assert asyncio.run(RevitChannel(host).execute(Job("select", {"command": "select"}))) == {
        "success": False,
        "command": "select",
        "error": POLICY_READ_ONLY_TEXT,
        "errorCode": "policy_blocked",
        "processId": 42,
        "revitVersion": "2026",
    }


def test_http_policy_denied_action_returns_policy_blocked(endpoint):
    host, state = endpoint
    state["status"] = 403
    state["error_text"] = "Blocked by organization policy: the tool 'select' is denied."
    assert asyncio.run(RevitChannel(host).execute(Job("select", {"command": "select"}))) == {
        "success": False,
        "command": "select",
        "error": "Blocked by organization policy: the tool 'select' is denied.",
        "errorCode": "policy_blocked",
        "processId": 42,
        "revitVersion": "2026",
    }


@pytest.mark.parametrize(
    "message,code",
    [
        (
            "Read-only is on for this Windows user (set from ribbon at 2026-10-22T12:00:00Z). Turn it off with the Model MCP ribbon button or by asking the assistant.",
            "read_only",
        ),
        ("Read-only is enforced by workstation policy; ask your administrator.", "policy_blocked"),
    ],
)
def test_http_action_preserves_workstation_lock_description(endpoint, message, code):
    host, state = endpoint
    state.update(status=403, error_text=message)
    result = asyncio.run(RevitChannel(host).execute(Job("select", {"command": "select"})))
    assert result == {
        "success": False,
        "command": "select",
        "error": message,
        "errorCode": code,
        "processId": 42,
        "revitVersion": "2026",
    }


def test_agent_installer_dry_run_has_one_json_object_and_no_writes():
    run_powershell(
        r"""
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PWD 'install.ps1'), [ref]$null, [ref]$null)
$ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst]
}, $false) | ForEach-Object { Invoke-Expression $_.Extent.Text }
$env:OS = 'Windows_NT'
$DryRun = $true
$Json = $true
$Version = 'latest'
function Get-Process { return @() }
function Invoke-RestMethod { throw 'DryRun accessed the network' }
function New-Item { throw 'DryRun wrote a file' }
function Start-Process { throw 'DryRun started a process' }
$lines = @(Invoke-AgentInstall)
if ($lines.Count -ne 1) { throw 'Expected exactly one stdout line' }
$result = $lines[0] | ConvertFrom-Json
if (!$result.ok -or $result.plan.Count -ne 5) { throw 'Missing installation plan' }
$Uninstall = $true
$result = Invoke-AgentInstall | ConvertFrom-Json
if (!$result.ok -or $result.plan.Count -ne 1 -or $result.plan[0] -notlike '*Uninstall*') { throw 'Missing uninstall plan' }
"""
    )


def test_script_build_payload_and_uninstall_remain_available():
    run_powershell(
        r"""
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PWD 'install.ps1'), [ref]$null, [ref]$null)
$ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst]
}, $false) | ForEach-Object { Invoke-Expression $_.Extent.Text }
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$repo = $root
$tempRoot = Join-Path $root 'stage'
$env:APPDATA = Join-Path $root 'appdata'
$InstallRoot = Join-Path $env:APPDATA 'Autodesk\Revit\Addins'
$Source = 'Build'
$SignThumbprint = $null
function dotnet {
    if (($args -join ' ') -notlike '*Release.R26*') { throw 'Wrong build year' }
    $global:LASTEXITCODE = 0
}
try {
    $output = Join-Path $root 'src/RevitModelMcp.Addin/bin/Release.R26'
    New-Item "$output/publish", $tempRoot -ItemType Directory -Force | Out-Null
    Set-Content "$output/RevitModelMcp.dll" 'test'
    Copy-Item 'src/RevitModelMcp.Addin/RevitModelMcp.addin' "$output/publish/"
    $payload = Get-Payload '2026'
    Install-Year '2026' $payload
    $installed = Join-Path $env:APPDATA 'Autodesk/Revit/Addins/2026'
    if (!(Test-Path "$installed/RevitModelMcp.addin")) { throw 'Build install failed' }
    Uninstall-Year '2026'
    if (Test-Path "$installed/RevitModelMcp.addin") { throw 'Manifest remains' }
    if (Test-Path "$installed/RevitModelMcp") { throw 'Payload remains' }
} finally { Remove-Item $root -Recurse -Force }
"""
    )


def test_agent_installer_resolves_and_verifies_remote_release_without_checkout():
    run_powershell(
        r"""
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PWD 'install.ps1'), [ref]$null, [ref]$null)
$ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst]
}, $false) | ForEach-Object { Invoke-Expression $_.Extent.Text }
$root = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
New-Item $root -ItemType Directory | Out-Null
$env:OS = 'Windows_NT'
$env:TEMP = $root
$repo = ''
$PSScriptRoot = ''
$Json = $true
$Uninstall = $true
$headers = @{}
function Get-Process { return @() }
function Invoke-RestMethod {
    param($Uri, $Headers)
    if ($Version -eq 'latest' -and $Uri -notlike '*/latest') { throw 'Wrong latest endpoint' }
    if ($Version -ne 'latest' -and $Uri -notlike '*/tags/v2.0.0') { throw 'Wrong exact endpoint' }
    return @{ tag_name = 'v2.0.0'; assets = @(
        @{ name = 'RevitModelMcp-2.0.0-SingleUser.msi'; browser_download_url = 'https://example.invalid/package' },
        @{ name = 'SHA256SUMS.txt'; browser_download_url = 'https://example.invalid/sums' }) }
}
function Invoke-WebRequest {
    param($Uri, $Headers, $OutFile, [switch]$UseBasicParsing)
    if ($Uri -like '*/package') {
        Set-Content -LiteralPath $OutFile 'MSI payload' -Encoding ASCII
        $script:hash = (Get-FileHash $OutFile -Algorithm SHA256).Hash
    } else { "$script:hash  RevitModelMcp-2.0.0-SingleUser.msi" | Set-Content $OutFile -Encoding ASCII }
}
function Start-Process {
    param($FilePath, $ArgumentList, [switch]$Wait, [switch]$PassThru)
    if ($FilePath -ne 'msiexec.exe' -or $ArgumentList -notlike '/x * /qn /norestart /l*v *') { throw 'Wrong MSI invocation' }
    return @{ ExitCode = 0 }
}
try {
    foreach ($Version in 'latest', '2.0.0') {
        $lines = @(Invoke-AgentInstall)
        if ($lines.Count -ne 1) { throw 'Expected one JSON object' }
        $result = $lines[0] | ConvertFrom-Json
        if (!$result.ok -or $result.version -ne '2.0.0') { throw 'Remote release was not verified' }
    }
    if (@(Get-ChildItem $root -Directory).Count) { throw 'Temporary download remains' }
} finally { Remove-Item $root -Recurse -Force }
"""
    )


def test_agent_installer_reports_claude_code_configuration_path():
    run_powershell(
        r"""
$ErrorActionPreference = 'Stop'
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PWD 'install.ps1'), [ref]$null, [ref]$null)
$ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst]
}, $false) | ForEach-Object { Invoke-Expression $_.Extent.Text }
$env:USERPROFILE = [IO.Path]::GetTempPath()
$env:CLAUDE_CONFIG_DIR = $null
if ((Get-ClaudeCodeConfigPath) -ne (Join-Path $env:USERPROFILE '.claude.json')) { throw 'Wrong default Claude Code config' }
$env:CLAUDE_CONFIG_DIR = Join-Path $env:USERPROFILE 'custom-config'
if ((Get-ClaudeCodeConfigPath) -ne (Join-Path $env:CLAUDE_CONFIG_DIR '.claude.json')) { throw 'Claude config override ignored' }
"""
    )


@pytest.mark.parametrize("phase", ["before_acceptance", "after_acceptance", "after_commit"])
def test_action_disconnect_recovers_only_original_request(endpoint, phase):
    host, state = endpoint
    state["drop_once"] = True
    if phase == "before_acceptance":
        state["poll_status"] = 404
    else:
        state["accept_before_drop"] = True
        state["forever"] = phase == "after_acceptance"
        state["polls"] = 1
    request_id = "c" * 32
    result = asyncio.run(
        RevitChannel(host).execute(
            Job("select", {"command": "select", "jobId": request_id, "elementIds": [42]})
        )
    )
    if phase == "after_commit":
        assert result["success"] is True
        assert result["data"] == "pong"
    else:
        assert result["errorCode"] == "outcome_unknown"
        assert result["jobId"] == request_id
        assert result["retryable"] is False
        assert "did not run" not in result["error"]
    assert state.get("executions", 0) == (0 if phase == "before_acceptance" else 1)
    assert sum(method == "POST" for method, _, _ in state["requests"]) == 1
    assert any(path == "/jobs/" + request_id for _, path, _ in state["requests"])


def test_http_headers_match_listener_rules(endpoint):
    host, state = endpoint
    assert asyncio.run(RevitChannel(host).execute(Job.ping()))["data"] == "pong"
    for headers in state["request_headers"]:
        assert headers["Host"] == urlsplit(host.host).netloc
        assert "Origin" not in headers
    assert state["request_headers"][-1]["Content-Type"] == "application/json"


@pytest.mark.parametrize(
    ("status", "reason"),
    [
        (400, "Host header is not allowed."),
        (403, "Origin header is not allowed."),
        (415, "Content-Type must be application/json."),
    ],
)
def test_header_refusal_is_clear_and_never_discloses_token(endpoint, status, reason):
    host, state = endpoint
    state["header_refusal"] = status, reason
    with pytest.raises(RevitChannelError, match=reason) as captured:
        asyncio.run(host.health())
    assert "read-only" not in str(captured.value)
    assert state["requests"] == [("GET", "/health", None)]


@pytest.mark.parametrize(
    ("status", "reason"),
    [
        (400, "Host header is not allowed."),
        (403, "Origin header is not allowed."),
        (415, "Content-Type must be application/json."),
    ],
)
def test_header_submission_refusal_is_pre_acceptance(endpoint, status, reason):
    host, state = endpoint
    asyncio.run(host.health())
    state["header_refusal"] = status, reason
    state["header_refusal_path"] = "/jobs"
    with pytest.raises(RevitChannelError, match=reason) as captured:
        asyncio.run(host.prepare_job("job.tmp", '{"command":"ping"}', "ping"))
    assert captured.value.before_send is True
    assert state["payload"] is None
    assert state["requests"][-1] == ("POST", "/jobs?timeout=0", "Bearer test-token")


def test_new_server_verifies_legacy_unauthenticated_health(endpoint):
    host, state = endpoint
    state["legacy_health"] = True
    assert asyncio.run(host.health())["commands"]
    assert state["requests"] == [
        ("GET", "/health", None),
        ("GET", "/health", "Bearer test-token"),
    ]
    assert len(state["nonces"]) == 1


@pytest.fixture
def release_smoke_http_check():
    script = (REPOSITORY / "build" / "release-smoke.ps1").read_text(encoding="utf-8-sig")
    driver = script.split("$driverSource = @'\n", 1)[1].split("\n'@", 1)[0]
    tree = ast.parse(driver)
    check = next(
        node
        for node in tree.body
        if isinstance(node, ast.AsyncFunctionDef) and node.name == "check_http"
    )
    rows = []
    namespace = {
        "urllib": urllib,
        "json": json,
        "HttpHost": HttpHost,
        "record": lambda *row: rows.append(row),
    }
    exec(
        compile(ast.Module(body=[check], type_ignores=[]), "release-smoke-driver", "exec"),
        namespace,
    )
    return namespace["check_http"], rows


def test_release_smoke_checks_private_and_authenticated_health(endpoint, release_smoke_http_check):
    host, state = endpoint
    check, rows = release_smoke_http_check
    asyncio.run(check(host.host, host.token))
    assert [row[:2] for row in rows] == [
        ("HTTP anonymous", True),
        ("HTTP authenticated", True),
    ]
    assert state["requests"] == [
        ("GET", "/health", None),
        ("GET", "/health", None),
        ("GET", "/health", "Bearer test-token"),
    ]


@pytest.mark.parametrize("legacy_health", [False, True])
def test_release_smoke_rejects_unauthenticated_details(
    endpoint, release_smoke_http_check, legacy_health
):
    host, state = endpoint
    state["legacy_health"] = legacy_health
    state["anonymous_health"] = {"error": "unauthorized", "commands": ["ping"]}
    check, rows = release_smoke_http_check
    with pytest.raises(AssertionError, match="Unauthenticated health"):
        asyncio.run(check(host.host, host.token))
    assert rows == []
    assert state["requests"] == [("GET", "/health", None)]


@pytest.mark.parametrize(
    "url",
    ["http://8.8.8.8:53110", "http://example.com", "http://[2001:db8::1]"],
)
def test_plain_http_to_public_hosts_is_rejected(url, monkeypatch):
    monkeypatch.delenv("REVIT_MCP_ALLOW_INSECURE_HTTP", raising=False)
    with pytest.raises(ValueError, match="Plain http://"):
        HttpHost(url)
    monkeypatch.setenv("REVIT_MCP_ALLOW_INSECURE_HTTP", "1")
    HttpHost(url)


@pytest.mark.parametrize(
    "url",
    [
        "http://localhost:1",
        "http://127.0.0.1:1",
        "http://[::1]:1",
        "http://192.168.1.5:1",
        "http://10.0.0.5:1",
        "http://100.100.1.1:1",
        "http://169.254.1.1:1",
        "https://example.com",
    ],
)
def test_plain_http_to_local_hosts_is_allowed(url, monkeypatch):
    monkeypatch.delenv("REVIT_MCP_ALLOW_INSECURE_HTTP", raising=False)
    HttpHost(url)


def test_oversized_http_response_is_refused(monkeypatch):
    import io

    from revit_model_mcp import http_host
    from revit_model_mcp.revit_channel import RevitChannelError

    monkeypatch.setattr(http_host, "MAX_HTTP_RESPONSE_BYTES", 8)

    class Response(io.BytesIO):
        status = 200
        headers = {}

        def __enter__(self):
            return self

        def __exit__(self, *args):
            return False

    host = HttpHost("http://127.0.0.1:1", "t" * 32)
    monkeypatch.setattr(host._opener, "open", lambda request, timeout: Response(b"x" * 9))
    with pytest.raises(RevitChannelError, match="exceeds"):
        asyncio.run(host._request("GET", "/health", authenticated=False))


@pytest.mark.parametrize("running", [True, False], ids=["running", "unknown"])
@pytest.mark.parametrize(
    "error", [TimeoutError("timed out"), urllib.error.URLError(TimeoutError("timed out"))]
)
def test_socket_timeout_of_a_result_poll_still_checks_the_job(endpoint, error, running):
    host, state = endpoint
    state.update(status=202, forever=True)
    open_url = host._opener.open
    polls = []

    def open_or_time_out(request, timeout):
        if request.get_method() == "GET" and "/jobs/" in request.full_url:
            polls.append(request.full_url)
            if len(polls) == 1 or not running:
                raise error
        return open_url(request, timeout=timeout)

    with patch.object(host._opener, "open", side_effect=open_or_time_out):
        if running:
            result = asyncio.run(RevitChannel(host).execute(Job.ping()))
            assert result["status"] == "running"
        else:
            with pytest.raises(ResponseTimeoutError, match="timed out"):
                asyncio.run(RevitChannel(host).execute(Job.ping()))
    assert len(polls) == 2
    assert sum(method == "POST" for method, _, _ in state["requests"]) == 1


def test_socket_timeout_of_a_submission_is_not_a_result_timeout(endpoint):
    host, _ = endpoint
    with patch.object(host._opener, "open", side_effect=TimeoutError("timed out")):
        with pytest.raises(RevitChannelError, match="timed out") as failure:
            asyncio.run(host._request("POST", "/jobs?timeout=0", b"{}", authenticated=False))
    assert not isinstance(failure.value, ResponseTimeoutError)
