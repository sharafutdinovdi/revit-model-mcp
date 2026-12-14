import asyncio
import base64
import json

import pytest

from revit_model_mcp.artifact_download import complete_code_result, save_batch_artifact
from revit_model_mcp.audit import batch
from revit_model_mcp.audit.result import build_result
from revit_model_mcp.audit.rules import load_rules

NON_FINITE = [float("nan"), float("inf"), float("-inf")]
MODEL = {"title": "Tower", "centralPath": r"C:\Private\Tower.rvt", "path": None}
RULES = load_rules(
    inline={
        "schema": 1,
        "name": "Checks",
        "rules": [
            {
                "id": "test",
                "title": "Test rule",
                "severity": "major",
                "check": {"type": "name_matches", "pattern": "^L[0-9]+$"},
            }
        ],
    }
)


def finding(measured):
    return {
        **RULES["rules"][0],
        "pack": "model-health",
        "status": "failed",
        "measured": measured,
        "population": 5,
        "threshold": {"max_count": 0},
        "element_ids": [],
        "element_ids_truncated": False,
        "reads": [],
        "skipped": [],
        "skippedCount": 0,
    }


@pytest.mark.parametrize("value", NON_FINITE)
def test_batch_artifact_rejects_non_finite(tmp_path, value):
    snapshot = json.dumps({"schemaVersion": 1, "value": value})
    assert "NaN" in snapshot or "Infinity" in snapshot
    result = {
        "artifactName": "snapshot_1.json",
        "artifact": base64.b64encode(snapshot.encode()).decode(),
    }
    with pytest.raises(ValueError):
        save_batch_artifact(result, str(tmp_path))
    assert list(tmp_path.iterdir()) == []


@pytest.mark.parametrize("value", NON_FINITE)
def test_code_result_artifact_is_reported_incomplete(value):
    content = json.dumps({"value": value})
    result = {
        "data": {
            "resultCompleteness": {"truncated": True},
            "resultArtifact": base64.b64encode(content.encode()).decode(),
        }
    }
    complete_code_result(result)
    artifact = result["data"]["resultArtifact"]
    assert artifact["complete"] is False
    assert "path" not in artifact


@pytest.mark.parametrize("value", NON_FINITE)
def test_single_audit_result_is_not_saved_with_non_finite(tmp_path, monkeypatch, value):
    monkeypatch.setenv("REVIT_MCP_AUDIT_DIR", str(tmp_path))
    with pytest.raises(ValueError):
        build_result(MODEL, RULES, [finding(value)], compare_with="none", save=True)
    assert not list(tmp_path.rglob("*.json"))


@pytest.mark.parametrize("value", NON_FINITE)
def test_batch_audit_is_not_saved_with_non_finite(tmp_path, monkeypatch, value):
    monkeypatch.setenv("REVIT_MCP_AUDIT_DIR", str(tmp_path / "audits"))
    (tmp_path / "m.json").write_text(
        json.dumps({"schemaVersion": 1, "historyKey": "a" * 64, "model": MODEL})
    )

    async def evaluate(self, rules):
        return [finding(value)]

    monkeypatch.setattr(batch.Evaluator, "evaluate", evaluate)
    monkeypatch.setattr(
        batch,
        "build_result",
        lambda *a, **k: {
            "model": {},
            "summary": {"byStatus": {}, "byDelta": {}, "v": value},
            "skipped": [],
            "skippedCount": 0,
            "savedTo": None,
        },
    )
    with pytest.raises(ValueError):
        asyncio.run(batch.audit_snapshots(str(tmp_path), RULES, save=True))
    assert not list((tmp_path / "audits").rglob("batches/*.json"))
