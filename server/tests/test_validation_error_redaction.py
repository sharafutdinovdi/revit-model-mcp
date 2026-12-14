import asyncio
from unittest.mock import patch

import pytest
from jsonschema import Draft202012Validator
from mcp.server.mcpserver.exceptions import ToolError

from revit_model_mcp import server
from revit_model_mcp.audit.result import format_validation_error, local_file_error

SECRET = "super-secret-token-123"
PATH = r"C:\Clients\SecretProject\model.rvt"


def first_error(schema, instance):
    return next(iter(Draft202012Validator(schema).iter_errors(instance)))


CASES = [
    ({"type": "integer"}, PATH, "root", "integer"),
    ({"enum": ["a", "b"]}, SECRET, "root", "allowed values"),
    ({"pattern": "^L[0-9]+$"}, PATH, "root", "^L[0-9]+$"),
    ({"minimum": 5}, -123456, "root", "minimum"),
    (
        {"type": "object", "properties": {"a": {"type": "string"}}, "required": ["a"]},
        {SECRET: PATH},
        "root",
        "'a'",
    ),
    (
        {"properties": {"a": {}}, "additionalProperties": False},
        {"a": 1, SECRET: PATH},
        "root",
        "unexpected property",
    ),
    (
        {
            "properties": {
                "rules": {
                    "type": "array",
                    "items": {"properties": {"pattern": {"type": "integer"}}},
                }
            }
        },
        {"rules": [{}, {"pattern": SECRET + PATH}]},
        "rules[1].pattern",
        "integer",
    ),
]


@pytest.mark.parametrize(("schema", "instance", "path", "constraint"), CASES)
def test_format_hides_instance(schema, instance, path, constraint):
    message = format_validation_error(first_error(schema, instance))
    assert path in message
    assert constraint in message
    for leaked in (SECRET, "SecretProject", "model.rvt", "-123456"):
        assert leaked not in message


@pytest.mark.parametrize("key", [SECRET, PATH])
@pytest.mark.parametrize(
    "keyword",
    [
        {"additionalProperties": {"type": "string"}},
        {"patternProperties": {".*": {"type": "string"}}},
    ],
)
def test_format_hides_object_keys(keyword, key):
    schema = {"type": "object", "properties": {"references": {"type": "object", **keyword}}}
    message = format_validation_error(first_error(schema, {"references": {key: 5}}))
    assert "references.<key>" in message
    assert SECRET not in message and "SecretProject" not in message


@pytest.mark.parametrize("redact", ["0", "1"])
def test_model_audit_hides_reference_keys(monkeypatch, redact):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", redact)
    rules = {"schema": 1, "name": "x", "rules": [], "references": {SECRET: 5, PATH: 5}}
    with pytest.raises(ToolError) as caught:
        asyncio.run(server.revit_model_audit(rules_inline=rules, save=False))
    text = str(caught.value)
    assert SECRET not in text and "SecretProject" not in text


@pytest.mark.parametrize("redact", ["0", "1"])
def test_local_file_error_validation(monkeypatch, redact):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", redact)
    error = first_error({"type": "integer"}, PATH + SECRET)
    message = local_file_error(error, PATH)
    assert "integer" in message
    assert SECRET not in message and "SecretProject" not in message


def test_local_file_error_redacts_unlisted_windows_path(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    message = local_file_error(ValueError(f"cannot read {PATH}"))
    assert "model.rvt" in message and "SecretProject" not in message


def test_model_audit_rejects_invalid_rules_without_echo(monkeypatch):
    for redact in ("0", "1"):
        monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", redact)
        rules = {
            "schema": 1,
            "name": "x",
            "rules": [{"id": "r", "title": "t", "severity": PATH + SECRET, "check": {}}],
        }
        with pytest.raises(ToolError) as caught:
            asyncio.run(server.revit_model_audit(rules_inline=rules, save=False))
        text = str(caught.value)
        assert SECRET not in text and "SecretProject" not in text


def test_redact_error_text(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    assert server._redact_error_text(f"failed {PATH}") == "failed model.rvt"


def test_capture_oserror_redacted(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    error = PermissionError(13, "Permission denied", r"C:\Clients\SecretProject\out\view.png")
    with patch("revit_model_mcp.issue_register.validate_capture", side_effect=error):
        with pytest.raises(ToolError) as caught:
            asyncio.run(server.revit_capture_elements([1]))
    text = str(caught.value)
    assert "Clients" not in text and "SecretProject" not in text


def test_capture_error_redacted(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    with patch(
        "revit_model_mcp.issue_register.validate_capture", side_effect=ValueError(f"bad {PATH}")
    ):
        with pytest.raises(ToolError) as caught:
            asyncio.run(server.revit_capture_elements([1]))
    assert "SecretProject" not in str(caught.value)
    assert "model.rvt" in str(caught.value)
