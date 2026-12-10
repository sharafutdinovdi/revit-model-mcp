import asyncio
import json
from unittest.mock import AsyncMock, MagicMock

import pytest

from revit_model_mcp.health_workbook import validate_health_path
from revit_model_mcp.http_host import HttpHost
from revit_model_mcp.pipe_host import PipeJobHost
from revit_model_mcp.snapshot_report import build_report

PNG = b"\x89PNG\r\n\x1a\ncontent"


@pytest.fixture
def roots(tmp_path, monkeypatch):
    root = tmp_path / "root"
    root.mkdir()
    outside = tmp_path / "outside"
    outside.mkdir()
    monkeypatch.setenv("REVIT_MCP_OUTPUT_ROOT", str(root))
    return root, outside


def test_pipe_artifact_outside_root_is_rejected(tmp_path, roots):
    _, outside = roots

    async def scenario():
        parent = MagicMock()
        parent.root = tmp_path
        host = PipeJobHost(parent, {"processId": 1}, AsyncMock())
        directory = tmp_path / "instances" / "1"
        directory.mkdir(parents=True)
        (directory / "view.png").write_bytes(PNG)
        host._result = json.dumps({"success": True, "data": {"fileName": "view.png"}})
        with pytest.raises(Exception, match="outside REVIT_MCP_OUTPUT_ROOT"):
            await host.finish_job("", [], True, str(outside / "view.png"))

    asyncio.run(scenario())
    assert not (outside / "view.png").exists()


def test_http_artifact_outside_root_is_rejected(roots):
    _, outside = roots
    host = HttpHost("http://127.0.0.1:1", "token")
    host._response = json.dumps({"success": True, "data": {"fileName": "view.png"}})
    host._job_id = "job"
    host._payload = {"view": "v"}
    headers = MagicMock()
    headers.get_content_type.return_value = "image/png"
    host._request = AsyncMock(return_value=(200, PNG, headers))
    with pytest.raises(ValueError, match="outside REVIT_MCP_OUTPUT_ROOT"):
        asyncio.run(host.finish_job("", [], True, str(outside / "view.png")))
    assert not (outside / "view.png").exists()


def test_health_path_outside_root_is_rejected(roots):
    root, outside = roots
    with pytest.raises(ValueError, match="outside REVIT_MCP_OUTPUT_ROOT"):
        validate_health_path(str(outside / "health.xlsx"))
    assert validate_health_path(str(root / "health.xlsx")) == root / "health.xlsx"


def test_snapshot_report_outside_root_is_rejected(tmp_path, roots):
    _, outside = roots
    with pytest.raises(ValueError, match="outside REVIT_MCP_OUTPUT_ROOT"):
        build_report(str(tmp_path), str(outside / "report.xlsx"))
    assert not (outside / "report.xlsx").exists()
