from __future__ import annotations

import base64
import contextvars
import json
import os
import tempfile
from pathlib import Path

from revit_model_mcp.actions import redact_model_paths
from revit_model_mcp.atomic_write import write_new_file
from revit_model_mcp.audit.result import local_file_error, redact_path
from revit_model_mcp.pack_transfer import safe_name
from revit_model_mcp.revit_channel import load_answer
from revit_model_mcp.tool_tests import decode_stored

# A caller that must compare original text sets a dict here and receives it before path redaction.
originals: contextvars.ContextVar[dict | None] = contextvars.ContextVar("originals", default=None)


def confine_output(path: str | Path) -> Path:
    """Return an absolute destination, confined to REVIT_MCP_OUTPUT_ROOT when it is set."""
    target = Path(path).expanduser().absolute()
    configured = os.environ.get("REVIT_MCP_OUTPUT_ROOT")
    if not configured:
        return target
    if not Path(configured).is_absolute():
        raise ValueError("REVIT_MCP_OUTPUT_ROOT must be an absolute path.")
    root = Path(configured).resolve()
    # Resolve through symlinks (including a symlinked final component) before comparing.
    resolved = Path(os.path.realpath(target))
    if resolved != root and root not in resolved.parents:
        raise ValueError("The output destination is outside REVIT_MCP_OUTPUT_ROOT.")
    return target


def preflight_artifact_target(output_path: str | None) -> None:
    if not output_path:
        return
    if Path(output_path).suffix.lower() != ".png":
        raise ValueError("The image destination must have a .png extension.")
    target = confine_output(output_path)
    if target.exists() or target.is_symlink():
        raise ValueError(f"Local file already exists: {redact_path(target)}")
    try:
        target.parent.mkdir(parents=True, exist_ok=True)
        descriptor, temporary = tempfile.mkstemp(prefix=f".{target.name}.", dir=target.parent)
        try:
            os.close(descriptor)
        finally:
            os.unlink(temporary)
    except OSError as error:
        raise ValueError(f"Cannot save image: {local_file_error(error, output_path)}") from error


def save_artifact(result: dict[str, object], output_path: str | None) -> str:
    name = result.get("artifactName")
    encoded = result.get("artifact")
    if not isinstance(name, str) or Path(name).name != name or not isinstance(encoded, str):
        raise ValueError("Remote response does not contain a safe image artifact.")
    if output_path and Path(output_path).suffix.lower() != ".png":
        raise ValueError("The image destination must have a .png extension.")
    image = base64.b64decode(encoded, validate=True)
    if not image.startswith(b"\x89PNG\r\n\x1a\n"):
        raise ValueError("The Revit endpoint did not return a PNG image.")
    try:
        target = (
            confine_output(output_path)
            if output_path
            else Path(tempfile.mkdtemp(prefix="revit-view-")) / name
        )
        target.parent.mkdir(parents=True, exist_ok=True)
        target = target.parent.resolve() / target.name
        write_new_file(target, lambda output: output.write(image))
    except OSError as error:
        raise ValueError(f"Cannot save image: {local_file_error(error, output_path)}") from error
    return str(target)


def save_batch_artifact(result: dict[str, object], output_dir: str) -> str:
    name = result.get("artifactName")
    encoded = result.get("artifact")
    if (
        not isinstance(name, str)
        or not name.startswith("snapshot_")
        or not name.endswith(".json")
        or not safe_name(name)
        or not isinstance(encoded, str)
    ):
        raise ValueError("Remote response does not contain a safe batch artifact.")
    content = base64.b64decode(encoded, validate=True)
    snapshot = load_answer(content)
    from revit_model_mcp.audit.result import model_identity, model_key

    identity = model_identity(snapshot)
    if identity.get("centralPath") or identity.get("path"):
        snapshot["historyKey"] = model_key(identity)
    snapshot = redact_model_paths(snapshot)
    content = json.dumps(snapshot, ensure_ascii=False, allow_nan=False).encode("utf-8")
    try:
        directory = confine_output(output_dir)
        directory.mkdir(parents=True, exist_ok=True)
        target = directory.resolve() / name
        write_new_file(target, lambda output: output.write(content))
    except OSError as error:
        raise ValueError(
            f"Cannot save batch artifact: {local_file_error(error, output_dir)}"
        ) from error
    return str(target)


def finish_response(result: dict) -> dict:
    """Prepare a Revit response for the client. Every response passes here, replayed ones too."""
    if (receiver := originals.get()) is not None:
        data = result.get("data") if isinstance(result.get("data"), dict) else {}
        tool = data.get("tool") if isinstance(data.get("tool"), dict) else {}
        for key, source in (
            ("error", result),
            ("returnValue", data),
            ("errors", data),
            ("tests", tool),
        ):
            if key in source:
                receiver[key] = source[key]
    result = redact_model_paths(result)
    complete_code_result(result)
    return decode_stored(result)


def complete_code_result(result: dict[str, object]) -> None:
    data = result.get("data")
    if not isinstance(data, dict):
        return
    completeness = data.get("resultCompleteness")
    if not isinstance(completeness, dict) or not completeness.get("truncated"):
        return
    result["partial"] = True
    skipped = result.setdefault("skipped", [])
    receipt = next((item for item in skipped if item.get("what") == "returnValue"), None)
    if receipt is None:
        receipt = {"what": "returnValue", "reason": "Inline result truncated."}
        skipped.append(receipt)
        result["skippedCount"] = result.get("skippedCount", 0) + 1
    receipt.update(completeness)
    encoded = data.pop("resultArtifact", None)
    try:
        if not isinstance(encoded, str):
            raise ValueError("Full result artifact is missing.")
        content = load_answer(base64.b64decode(encoded, validate=True))
        if (receiver := originals.get()) is not None:
            receiver["fullResult"] = content
        content = json.dumps(
            redact_model_paths(content), ensure_ascii=False, allow_nan=False
        ).encode("utf-8")
        target = Path(tempfile.mkdtemp(prefix="revit-code-result-")) / "result.json"
        write_new_file(target, lambda output: output.write(content))
        data["resultArtifact"] = {"path": str(target), "format": "json", "complete": True}
    except (ValueError, OSError) as error:
        message = local_file_error(error)
        data["resultArtifact"] = {"complete": False, "error": message}
        skipped.append({"what": "resultArtifact", "reason": message})
        result["skippedCount"] += 1
