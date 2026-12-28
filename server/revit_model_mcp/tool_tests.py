"""Test cases for saved tools and inline scripts, run through the existing code commands.

Every model case is a dry run. A case passes only when the response proves each assertion and
the rollback; missing evidence makes it uncertain.
"""

from __future__ import annotations

import hashlib
import json
import re
import xml.etree.ElementTree as ElementTree
from dataclasses import dataclass, field
from pathlib import Path, PureWindowsPath
from time import monotonic
from typing import Annotated, Any, Literal

from mcp.server.mcpserver.exceptions import ToolError
from pydantic import BaseModel, ConfigDict, Field, TypeAdapter, ValidationError, model_validator

from revit_model_mcp.atomic_write import write_new_file
from revit_model_mcp.policy import POLICY_BLOCKED
from revit_model_mcp.revit_channel import JobPickupTimeoutError, ResponseTimeoutError, load_answer

MAX_CASES = 50
MAX_STORED_BYTES = 65536
MAX_PENDING_RUNS = 20
MAX_ERRORS = 10
MAX_SKIPPED = 20
LOST_TEXT = "Path redaction on the Revit workstation changed the text to compare."
PASSED, FAILED, UNCERTAIN = "passed", "failed", "uncertain"
NEEDS_CONFIRMATION = "needs_confirmation"
REFUSALS = {"read_only", POLICY_BLOCKED}
CLEAN_OUTCOMES = {"rolledBack", "unchanged"}
ROLLBACK_NOTE = (
    "Rollback covers model changes only. It does not undo file, process or network effects."
)
WORKSHARED_WARNING = (
    "This model is workshared. Rolled-back edits can leave elements borrowed. "
    "Relinquish or synchronize, or test a detached copy."
)
_PATH_VALUE = re.compile(r"(?:[A-Za-z]:[\\/]|\\\\|RSN://)")
# The start of another absolute path. The drive in an extended path such as \\?\C:\ is not one.
_NEXT_PATH = re.compile(
    r"(?!\A)(?<!\A\\\\[?.]\\)"
    r"(?=(?<![A-Za-z])[A-Za-z]:[\\/]|(?<=[\s\"'(\[,;=])\\\\[^\\/\s]|RSN://)"
)
_SCRIPT_LINE = re.compile(r"submitted\.cs:\D*(\d+)")
_PATH_STEP = re.compile(r"\.([A-Za-z_][\w-]*)|\[(\d+)\]|\['([^']+)'\]")
_XML_INVALID = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\ud800-\udfff\ufffe\uffff]")


class _Model(BaseModel):
    model_config = ConfigDict(extra="forbid")


Count = Annotated[int, Field(strict=True, ge=0)]


class CountRange(_Model):
    min: Count | None = None
    max: Count | None = None

    @model_validator(mode="after")
    def bounded(self):
        if self.min is None and self.max is None:
            raise ValueError("min or max is required.")
        if self.min is not None and self.max is not None and self.min > self.max:
            raise ValueError("min exceeds max.")
        return self


BlastRadius = dict[Literal["added", "modified", "deleted"], CountRange]


class ResultExpectation(_Model):
    path: Annotated[str, Field(max_length=500, description="$, $.key, $['key'] or $[0]")]
    equals: Any
    tolerance: Annotated[float, Field(ge=0, allow_inf_nan=False)] | None = None

    @model_validator(mode="after")
    def supported(self):
        parse_path(self.path)
        if self.tolerance is not None and not _is_number(self.equals):
            raise ValueError("tolerance requires a number in equals.")
        return self


class CaseExpectation(_Model):
    compiled: bool | None = None
    success: bool | None = None
    error_contains: Annotated[str, Field(min_length=1, max_length=2000)] | None = None
    max_script_warnings: Count | None = None
    max_seconds: Annotated[float, Field(gt=0, allow_inf_nan=False)] | None = None
    blast_radius: Annotated[BlastRadius, Field(min_length=1)] | None = None
    result: Annotated[list[ResultExpectation], Field(max_length=50)] | None = None

    @property
    def expects_compiled(self) -> bool:
        return self.compiled is not False

    @property
    def expects_success(self) -> bool:
        return self.error_contains is None if self.success is None else self.success


class ToolTestCase(_Model):
    name: Annotated[str, Field(min_length=1, max_length=120, pattern=r"\S")]
    args: dict[str, Any] = Field(default_factory=dict)
    transaction: Literal["auto", "group"] | None = None
    compile_only: bool = False
    expect: CaseExpectation = Field(default_factory=CaseExpectation)

    @model_validator(mode="after")
    def consistent(self):
        expect = self.expect
        run_fields = [
            name
            for name in ("success", "max_seconds", "blast_radius", "result")
            if getattr(expect, name) is not None
        ]
        if self.compile_only and run_fields:
            raise ValueError(
                f"compile_only does not run the script: remove {', '.join(run_fields)}."
            )
        if not expect.expects_compiled and run_fields:
            raise ValueError(f"compiled=false never runs: remove {', '.join(run_fields)}.")
        if self.compile_only and expect.expects_compiled and expect.error_contains is not None:
            raise ValueError("error_contains with compile_only requires compiled=false.")
        if expect.success and expect.error_contains is not None:
            raise ValueError("error_contains requires a failing script.")
        if not expect.expects_success and (expect.blast_radius or expect.result):
            raise ValueError("blast_radius and result require a successful script.")
        return self


def _distinct_names(cases: list[ToolTestCase]) -> list[ToolTestCase]:
    if len({case.name for case in cases}) != len(cases):
        raise ValueError("Test case names must be distinct.")
    return cases


Cases = Annotated[list[ToolTestCase], Field(min_length=1, max_length=MAX_CASES)]
_CASES = TypeAdapter(Cases)


def parse_cases(value: Any) -> list[ToolTestCase]:
    """Validate cases from a request or a stored revision."""
    try:
        return _distinct_names(_CASES.validate_python(value))
    except ValidationError as error:
        first = error.errors(include_url=False, include_input=False)[0]
        where = ".".join(str(part) for part in first["loc"])
        message = f"Invalid test cases at {where or 'tests'}: {first['msg']}"
        raise ToolError(_redact(message)) from error
    except ValueError as error:
        raise ToolError(f"Invalid test cases: {error}") from error


def stored_text(cases: list[dict[str, Any]] | None) -> str | None:
    """Validate cases for revit_save_tool; an empty list clears the stored cases."""
    if cases is None:
        return None
    if cases:
        parse_cases(cases)
    try:
        text = json.dumps(cases, ensure_ascii=False, allow_nan=False, separators=(",", ":"))
    except ValueError as error:
        raise ToolError("Test cases must contain finite JSON values.") from error
    if len(text.encode("utf-8", "surrogatepass")) > MAX_STORED_BYTES:
        raise ToolError("Test cases exceed 64 KB.")
    return text


def _is_original(text: str, tests_hash: Any) -> bool:
    """The add-in hashes the stored text, so a rewrite by its path redaction shows here."""
    return hashlib.sha256(text.encode("utf-8", "surrogatepass")).hexdigest() == tests_hash


def decode_stored(response: dict[str, Any]) -> dict[str, Any]:
    """Return stored cases as JSON values instead of text, with paths redacted when enabled."""
    data = response.get("data")
    tool = data.get("tool") if isinstance(data, dict) else None
    if isinstance(tool, dict) and isinstance(text := tool.get("tests"), str):
        try:
            cases = load_answer(text)
        except ValueError:
            cases = text  # Path redaction on the workstation can break the JSON text.
        tool["tests"] = _redact(cases)
        changed = tool["tests"] != cases or (
            "testsHash" in data and not _is_original(text, data["testsHash"])
        )
        if changed:
            response.setdefault("warnings", []).append(
                "Path redaction changed the shown test cases. The stored cases are unchanged; "
                "do not save the shown ones back."
            )
    return response


def parse_path(path: str) -> list[str | int]:
    """Read the supported JSON path subset: $, .key, ['key'] and [index]."""
    steps: list[str | int] = []
    position = 1
    while path.startswith("$") and position < len(path):
        match = _PATH_STEP.match(path, position)
        if match is None:
            break
        key, index, quoted = match.groups()
        steps.append(int(index) if index is not None else key or quoted)
        position = match.end()
    if not path.startswith("$") or position != len(path):
        raise ValueError("path must use $, .key, ['key'] and [index] only.")
    return steps


def _is_number(value: Any) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def _same(expected: Any, actual: Any) -> bool:
    """Compare JSON values. Unlike Python, true is not 1."""
    if _is_number(expected) and _is_number(actual):
        return expected == actual
    if type(expected) is not type(actual):
        return False
    if isinstance(expected, dict):
        return expected.keys() == actual.keys() and all(
            _same(value, actual[key]) for key, value in expected.items()
        )
    if isinstance(expected, list):
        return len(expected) == len(actual) and all(map(_same, expected, actual))
    return expected == actual


def _close(expected: ResultExpectation, actual: float) -> bool:
    try:
        return abs(actual - expected.equals) <= expected.tolerance
    except OverflowError:  # A huge integer has no float value to subtract.
        return False


def _redact(value: Any) -> Any:
    from revit_model_mcp.actions import env_flag, redact_model_paths

    if isinstance(value, str):
        if _PATH_VALUE.match(value) and env_flag("REVIT_MCP_REDACT_PATHS", False):
            # The pattern for paths inside sentences stops at characters that a path can contain.
            return "".join(PureWindowsPath(part).name for part in _NEXT_PATH.split(value))
        return redact_model_paths({"error": value})["error"]
    if isinstance(value, dict):
        redacted: dict[Any, Any] = {}
        for key, item in value.items():
            shown = unique = _redact(key)
            number = 2
            while unique in redacted:
                unique = f"{shown} ({number})"
                number += 1
            redacted[unique] = _redact(item)
        return redacted
    if isinstance(value, list):
        return [_redact(item) for item in value]
    return value


def _has_text(value: Any) -> bool:
    """True when path redaction could have changed the value. Keys are text too."""
    if isinstance(value, list):
        return any(map(_has_text, value))
    return isinstance(value, str) or (isinstance(value, dict) and bool(value))


@dataclass
class _Case:
    case: ToolTestCase
    transaction: str
    report: dict[str, Any] = field(default_factory=dict)
    failed: list[dict[str, Any]] = field(default_factory=list)
    unproven: list[dict[str, str]] = field(default_factory=list)
    blocked: bool = False

    def check(self, assertion: str, expected: Any, actual: Any, passed: bool) -> None:
        if not passed:
            self.failed.append({"assertion": assertion, "expected": expected, "actual": actual})

    def miss(self, assertion: str, reason: str) -> None:
        self.unproven.append({"assertion": assertion, "reason": reason})

    def block(self, assertion: str, reason: str) -> None:
        """Record missing evidence that outweighs any failed assertion."""
        self.blocked = True
        self.miss(assertion, reason)

    def check_text(self, text: str, lost: bool) -> None:
        needle = self.case.expect.error_contains
        if needle is None:
            return
        if lost:
            self.miss("error_contains", LOST_TEXT)
        else:
            self.check("error_contains", needle, text, needle in text)

    def finish(self) -> dict[str, Any]:
        status = (
            UNCERTAIN
            if self.blocked
            else FAILED
            if self.failed
            else UNCERTAIN
            if self.unproven
            else PASSED
        )
        report = {
            "name": self.case.name,
            "status": status,
            "transaction": self.transaction,
            **self.report,
        }
        if self.failed:
            report["failedAssertions"] = self.failed
        if self.unproven:
            report["unproven"] = self.unproven
        return _redact(report)


@dataclass
class _Run:
    """One suite. It outlives a call only while a confirmation is pending."""

    request: str
    code: str
    cases: list[ToolTestCase]
    name: str | None = None
    revision: str | None = None
    binding: str | None = None
    pack_transaction: str | None = None
    document: str | None = None
    process_id: int | None = None
    compiled: dict[str, dict[str, Any]] = field(default_factory=dict)
    results: list[dict[str, Any]] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)
    stop_reason: str | None = None

    def warn(self, text: str) -> None:
        if text not in self.warnings:
            self.warnings.append(text)

    def data(self, status: str | None = None) -> dict[str, Any]:
        counts = {
            state: sum(result["status"] == state for result in self.results)
            for state in (PASSED, FAILED, UNCERTAIN)
        }
        if status is None:
            status = FAILED if counts[FAILED] else UNCERTAIN if counts[UNCERTAIN] else PASSED
        data: dict[str, Any] = {
            "status": status,
            **({"toolName": self.name, "revision": self.revision} if self.name else {}),
            "totals": {
                "cases": len(self.cases),
                **counts,
                "notRun": len(self.cases) - len(self.results),
            },
            "cases": self.results,
            "note": ROLLBACK_NOTE,
        }
        if self.warnings:
            data["warnings"] = self.warnings
        if self.stop_reason:
            data["stopReason"] = self.stop_reason
        return data

    def not_run(self) -> list[ToolTestCase]:
        return self.cases[len(self.results) :]


class ToolTestRunner:
    def __init__(self, send, select_process) -> None:
        self._send = send
        self._select_process = select_process
        self._pending: dict[str, _Run] = {}

    async def run(
        self,
        *,
        name: str | None,
        code: str | None,
        cases: list[ToolTestCase] | None,
        document: str | None,
        process_id: int | None,
        confirm_token: str | None,
        timeout_seconds: int,
        stop_on_failure: bool,
        junit_path: str | None,
    ) -> dict[str, Any]:
        if (name is None) == (code is None):
            raise ToolError("Pass either name or code.")
        target = _junit_target(junit_path)
        request = json.dumps(
            [
                name,
                code,
                None if cases is None else [case.model_dump(mode="json") for case in cases],
                document,
                process_id,
                stop_on_failure,
                junit_path,
                timeout_seconds,
            ],
            sort_keys=True,
        )
        if confirm_token is not None:
            run = self._pending.pop(confirm_token, None)
            if run is None or run.request != request:
                raise ToolError(
                    "confirm_token does not match a pending test run with these arguments. "
                    "Repeat the call without confirm_token."
                )
        else:
            run = await self._start(request, name, code, cases, document, process_id)
            if isinstance(run, dict):
                return run

        token = confirm_token
        while run.not_run():
            case = run.not_run()[0]
            result = await self._case(run, case, token, timeout_seconds)
            token = None
            if "challenge" in result:
                return self._challenge(run, result["challenge"])
            run.results.append(result)
            if (
                not run.stop_reason
                and stop_on_failure
                and result["status"] != PASSED
                and run.not_run()
            ):
                run.stop_reason = f"Stopped after case '{result['name']}'."
            if run.stop_reason:
                break
        data = run.data()
        if target is not None:
            _write_junit(run, target, data)
        response = {"success": True, "command": "test-tool", "data": data}
        if waiting := run.not_run():
            response["skipped"] = [
                {"what": f"case {_redact(case.name)}", "reason": run.stop_reason}
                for case in waiting
            ]
            response["skippedCount"] = len(waiting)
        return response

    async def _start(self, request, name, code, cases, document, process_id):
        if name is None:
            if not cases:
                raise ToolError("cases are required with inline code.")
            if any(case.args for case in cases):
                raise ToolError("args require a saved tool. Inline code takes no arguments.")
            run = _Run(request, code, parse_cases(cases), document=document, process_id=process_id)
            return await self._target(run)
        response, originals = await self._capture("get-tool", name=name, process_id=process_id)
        if response.get("success") is not True:
            return response
        data = response.get("data") or {}
        tool = data.get("tool")
        if not isinstance(tool, dict) or not isinstance(tool.get("code"), str):
            raise ToolError("The saved tool response has no source.")
        if cases is None:
            stored = originals.get("tests")
            if not stored:
                raise ToolError(f"{name} has no stored test cases. Pass cases, or save them first.")
            if not isinstance(stored, str) or not _is_original(stored, data.get("testsHash")):
                raise ToolError(
                    f"The original test cases of {name} are not available, because path redaction "
                    "on the Revit workstation changed them. Nothing ran. Pass cases instead."
                )
            cases = load_answer(stored)
        parsed = parse_cases(cases)
        if tool.get("form") and any(not case.compile_only for case in parsed):
            raise ToolError(
                f"{name} has a managed form. Only compile_only cases are supported for it."
            )
        run = _Run(
            request,
            tool["code"],
            parsed,
            name=name,
            revision=tool.get("revision"),
            binding=data.get("toolBinding"),
            pack_transaction=tool.get("packTransaction"),
            document=document,
            process_id=process_id,
        )
        if not run.binding and any(not case.compile_only for case in parsed):
            raise ToolError(
                "This add-in cannot confirm which tool revision it runs. Nothing ran. "
                "Update the add-in, or use compile_only cases."
            )
        return await self._target(run)

    async def _target(self, run: _Run) -> _Run | dict[str, Any]:
        """Choose the Revit process by the rules for actions before anything compiles."""
        if all(case.compile_only for case in run.cases):
            return run
        selected = await self._select_process(run.document, run.process_id)
        if isinstance(selected, dict):
            return selected
        run.process_id = selected
        return run

    def _challenge(self, run: _Run, response: dict[str, Any]) -> dict[str, Any]:
        self._pending[response["data"]["confirmToken"]] = run
        if len(self._pending) > MAX_PENDING_RUNS:
            self._pending.pop(next(iter(self._pending)))
        return {**response, "data": {**run.data(NEEDS_CONFIRMATION), **response["data"]}}

    async def _capture(self, command: str, **arguments) -> tuple[dict[str, Any], dict[str, Any]]:
        """Send one command. Return its response and the original text from before path redaction."""
        from revit_model_mcp.artifact_download import originals

        received: dict[str, Any] = {}
        reset = originals.set(received)
        try:
            return await self._send(command, **arguments), received
        finally:
            originals.reset(reset)

    async def _command(self, run: _Run, command: str, timeout_seconds: int, **payload):
        """Send one command and return its response or an uncertain-outcome message."""
        try:
            response, originals = await self._capture(
                command,
                document=None if command == "jobs" else run.document,
                process_id=run.process_id,
                timeout_seconds=timeout_seconds,
                **payload,
            )
        except ToolError as error:
            timed_out = isinstance(error.__cause__, (ResponseTimeoutError, JobPickupTimeoutError))
            if not run.results and not run.compiled and not timed_out:
                raise
            return {"success": False, "error": str(error)}
        if run.process_id is None:
            process_id = response.get("processId") or (response.get("responder") or {}).get(
                "processId"
            )
            if isinstance(process_id, int) and process_id > 0:
                run.process_id = process_id
        return _with_originals(response, originals)

    async def _compile(self, run: _Run, transaction: str, timeout_seconds: int):
        if transaction in run.compiled:
            return run.compiled[transaction]
        response = await self._command(
            run,
            "compile-code",
            timeout_seconds,
            pickup_limit_seconds=timeout_seconds,
            code=run.code,
            transaction=transaction,
        )
        data = response.get("data")
        if response.get("success") is True and isinstance(data, dict):
            if isinstance(data.get("compiled"), bool):
                run.compiled[transaction] = response
        return response

    async def _case(self, run: _Run, case: ToolTestCase, token: str | None, timeout_seconds: int):
        deadline = monotonic() + timeout_seconds
        transaction = run.pack_transaction or case.transaction or "auto"
        state = _Case(case, transaction)
        if case.transaction not in (None, transaction):
            run.warn(f"The installed pack fixes transaction={transaction} for this tool.")
        response = await self._compile(run, transaction, timeout_seconds)
        if transaction not in run.compiled:
            self._no_evidence(run, state, "compiled", response)
            return state.finish()
        compiled = _check_compilation(state, response)
        if any(
            result["transaction"] == transaction and "compileMs" in result for result in run.results
        ):
            state.report["compileMs"] = 0  # An earlier case already reports this compilation.
        if case.compile_only or not compiled or not case.expect.expects_compiled:
            return state.finish()
        remaining = int(deadline - monotonic())
        if remaining < 1:
            state.block("success", "The case reached its timeout before the script ran.")
            return state.finish()

        payload: dict[str, Any] = {
            "transaction": transaction,
            "dryRun": True,
            "confirmToken": token,
            "profile": True,
        }
        if run.name is None:
            payload["code"] = run.code
        else:
            payload["name"] = run.name
            payload["toolBinding"] = run.binding
            payload["toolArgs"] = json.dumps(case.args, sort_keys=True, allow_nan=False)
        response = await self._command(
            run, "execute-code" if run.name is None else "run-tool", remaining, **payload
        )
        while response.get("status") == "running" and response.get("jobId"):
            state.report["jobId"] = response["jobId"]
            remaining = int(deadline - monotonic())
            if remaining < 1:
                break
            # The last seconds are left for the answer itself.
            wait = min(max(remaining - 5, 0), 40)
            response = await self._command(
                run, "jobs", remaining, fetchJobId=response["jobId"], waitSeconds=wait
            )
        data = response.get("data")
        if (
            isinstance(data, dict)
            and data.get("needsConfirmation") is True
            and isinstance(data.get("confirmToken"), str)
        ):
            return {"challenge": response}
        self._evaluate_run(run, state, response)
        return state.finish()

    def _no_evidence(self, run: _Run, state: _Case, assertion: str, response) -> None:
        """The outcome is unknown. Only a refusal leaves the rest of the suite trustworthy."""
        if response.get("status") == "running":
            reason = str(response.get("message") or "The case is still running after its timeout.")
        else:
            reason = str(response.get("error") or "The response has no result.")
        state.block(assertion, reason)
        if isinstance(job_id := response.get("jobId"), str):
            state.report["jobId"] = job_id
        if response.get("errorCode") not in REFUSALS:
            run.stop_reason = (
                f"Stopped after case '{_redact(state.case.name)}': its outcome is unknown."
            )

    def _evaluate_run(self, run: _Run, state: _Case, response: dict[str, Any]) -> None:
        data = response.get("data")
        error = str(response.get("error") or "")
        expect = state.case.expect
        if response.get("success") is False and not data and error.startswith("args."):
            # Argument validation refuses the call before the script and its transaction exist.
            state.report["error"] = {"message": error}
            state.check("success", expect.expects_success, False, not expect.expects_success)
            state.check_text(error, _lost(response, "error"))
            if expect.max_seconds is not None:
                state.miss("max_seconds", "The script did not run.")
            return
        if (
            not isinstance(data, dict)
            or data.get("dryRun") is not True
            or not isinstance(response.get("success"), bool)
            or "compilationHash" not in data
        ):
            self._no_evidence(run, state, "success", response)
            return
        if data.get("isWorkshared") is True:
            run.warn(WORKSHARED_WARNING)
        if isinstance(data.get("warning"), str):
            state.report["warning"] = data["warning"]
        if isinstance(data.get("title"), str):
            state.report["document"] = data["title"]
        profile = data.get("profile") if isinstance(data.get("profile"), dict) else {}
        execute_ms = profile.get("executeMs")
        state.report["executeMs"] = execute_ms
        radius = data.get("blastRadius")
        state.report["blastRadius"] = radius
        succeeded = response["success"]
        if not succeeded:
            stack = str(data.get("stackTrace") or "")
            line = _SCRIPT_LINE.search(stack)
            state.report["error"] = {
                "message": error,
                "type": data.get("exceptionType"),
                "line": int(line.group(1)) if line else None,
                "stackTrace": stack or None,
            }
        receipts = data.get("documentReceipts")
        if (
            data.get("rolledBack") is not True
            or data.get("committed") is True
            or any(
                not isinstance(receipt, dict) or receipt.get("outcome") not in CLEAN_OUTCOMES
                for receipt in receipts or []
            )
        ):
            state.block("rollback", "The response does not prove that every change rolled back.")
            run.stop_reason = (
                f"Stopped after case '{_redact(state.case.name)}': its rollback is not verified."
            )
        if data["compilationHash"] != run.compiled[state.transaction]["data"].get(
            "compilationHash"
        ):
            state.block("compiled", "The source changed between the compile check and the run.")
        if not succeeded and (
            data.get("executionStarted") is not True or data.get("cancelled") is True
        ):
            state.block("success", error or "The response does not prove that the script ran.")
            return
        complete = _check_complete(state, response)

        state.check(
            "success", expect.expects_success, succeeded, succeeded == expect.expects_success
        )
        if not succeeded:
            if not expect.expects_success:
                state.check_text(error, _lost(response, "error"))
        if expect.max_seconds is not None:
            if not _is_number(execute_ms):
                state.miss("max_seconds", "The response has no execution time.")
            else:
                seconds = execute_ms / 1000
                state.check(
                    "max_seconds", expect.max_seconds, seconds, seconds <= expect.max_seconds
                )
        if succeeded:
            _check_blast_radius(state, radius)
            if complete:
                _check_result(state, response)


def _with_originals(response: dict[str, Any], originals: dict[str, Any]) -> dict[str, Any]:
    """Restore the text from before path redaction. A full result also replaces a truncated one."""
    data = response.get("data")
    if not isinstance(data, dict):
        return {**response, "error": originals["error"]} if "error" in originals else response
    data = {
        **data,
        **{key: originals[key] for key in ("returnValue", "errors") if key in originals},
    }
    response = {**response, "data": data}
    if "error" in originals:
        response["error"] = originals["error"]
    if "fullResult" not in originals:
        return response
    data["returnValue"] = originals["fullResult"]
    data.pop("resultCompleteness", None)
    listed = response.get("skipped") or []
    skipped = [
        item
        for item in listed
        if not isinstance(item, dict) or item.get("what") not in {"returnValue", "resultArtifact"}
    ]
    dropped = len(listed) - len(skipped)
    count = max((response.get("skippedCount") or 0) - dropped, len(skipped))
    response.update(partial=count > 0, skipped=skipped, skippedCount=count)
    return response


def _lost(response: dict[str, Any], field: str) -> bool:
    """True when the Revit workstation redacted the field, so its original text is gone."""
    return field in (response.get("redactedFields") or [])


def _check_complete(state: _Case, response: dict[str, Any]) -> bool:
    """Look for skipped, truncated and partial markers at any depth."""
    places: list[str] = []
    skipped: list[Any] = []
    unlisted = 0

    def visit(value: Any, place: str) -> None:
        nonlocal unlisted
        if isinstance(value, list):
            for index, item in enumerate(value):
                visit(item, f"{place}[{index}]")
        if not isinstance(value, dict):
            return
        listed = value.get("skipped") if isinstance(value.get("skipped"), list) else []
        count = value.get("skippedCount")
        count = max(count, len(listed)) if _is_number(count) else len(listed)
        if count > 0 or value.get("truncated") is True or value.get("partial") is True:
            places.append(place)
        unlisted = max(unlisted, count - len(listed))
        skipped.extend(item for item in listed if item not in skipped)
        for key, item in value.items():
            if key != "skipped":
                visit(item, f"{place}.{key}")

    visit(response, "response")
    if places:
        state.report["skipped"] = skipped[:MAX_SKIPPED]
        state.report["skippedCount"] = max(len(skipped) + unlisted, 1)
        state.block("complete", f"The response is incomplete at {', '.join(places[:5])}.")
    return not places


def _check_compilation(state: _Case, response: dict[str, Any]) -> bool:
    data = response["data"]
    compiled = data["compiled"] and data.get("entryValid") is not False
    errors = [item for item in data.get("errors") or [] if isinstance(item, dict)]
    warnings = data.get("scriptWarnings")
    state.report["compileMs"] = response.get("elapsedMs")
    state.report["scriptWarnings"] = warnings
    _check_complete(state, response)
    if not compiled:
        state.report["compileErrors"] = [
            {key: item.get(key) for key in ("line", "column", "id", "message")}
            for item in errors[:MAX_ERRORS]
        ]
    expect = state.case.expect
    state.check("compiled", expect.expects_compiled, compiled, compiled == expect.expects_compiled)
    if not compiled and not expect.expects_compiled:
        text = "\n".join(f"{item.get('id')}: {item.get('message')}" for item in errors)
        state.check_text(text, _lost(response, "errors"))
    if expect.max_script_warnings is not None:
        if isinstance(warnings, list):
            state.check(
                "max_script_warnings",
                expect.max_script_warnings,
                len(warnings),
                len(warnings) <= expect.max_script_warnings,
            )
        else:
            state.miss("max_script_warnings", "The response has no script warning list.")
    return compiled


def _check_blast_radius(state: _Case, radius: Any) -> None:
    for key, bounds in (state.case.expect.blast_radius or {}).items():
        actual = radius.get(key) if isinstance(radius, dict) else None
        if not _is_number(actual):
            state.miss(f"blast_radius.{key}", "The response has no change count.")
            continue
        inside = (bounds.min is None or actual >= bounds.min) and (
            bounds.max is None or actual <= bounds.max
        )
        state.check(f"blast_radius.{key}", bounds.model_dump(exclude_none=True), actual, inside)


def _check_result(state: _Case, response: dict[str, Any]) -> None:
    if not (expected := state.case.expect.result):
        return
    data = response["data"]
    lost = _lost(response, "returnValue")
    for item in expected:
        assertion = f"result {item.path}"
        if "returnValue" not in data:
            state.miss(assertion, "The response has no return value.")
            continue
        actual, found = data["returnValue"], True
        for step in parse_path(item.path):
            if isinstance(step, int):
                found = isinstance(actual, list) and step < len(actual)
            else:
                found = isinstance(actual, dict) and step in actual
            if not found:
                break
            actual = actual[step]
        if lost and (not found or _has_text(actual)):
            state.miss(assertion, LOST_TEXT)
        elif not found:
            state.failed.append(
                {"assertion": assertion, "expected": item.equals, "actual": None, "missing": True}
            )
        elif item.tolerance is not None and _is_number(actual):
            state.check(assertion, item.equals, actual, _close(item, actual))
        else:
            state.check(assertion, item.equals, actual, _same(item.equals, actual))


def _junit_target(path: str | None) -> Path | None:
    if path is None:
        return None
    from revit_model_mcp.artifact_download import confine_output
    from revit_model_mcp.audit.result import local_file_error, redact_path

    try:
        if Path(path).suffix.lower() != ".xml":
            raise ValueError("junit_path must have an .xml extension.")
        target = confine_output(path)
        if target.exists() or target.is_symlink():
            raise ValueError(f"Local file already exists: {redact_path(target)}")
        return target.parent.resolve() / target.name
    except (OSError, ValueError) as error:
        raise ToolError(local_file_error(error, path)) from error


def _xml(value: Any) -> str:
    text = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)
    return _XML_INVALID.sub("\ufffd", text)


def _write_junit(run: _Run, target: Path, data: dict[str, Any]) -> None:
    from revit_model_mcp.audit.result import local_file_error, redact_path

    suite_name = run.name or "inline code"
    totals = data["totals"]
    suite = ElementTree.Element(
        "testsuite",
        name=suite_name,
        tests=str(totals["cases"]),
        failures=str(totals[FAILED]),
        errors=str(totals[UNCERTAIN]),
        skipped=str(totals["notRun"]),
    )
    seconds = 0.0
    for result in run.results:
        elapsed = sum(
            result[key] / 1000 for key in ("compileMs", "executeMs") if _is_number(result.get(key))
        )
        seconds += elapsed
        element = ElementTree.SubElement(
            suite,
            "testcase",
            classname=suite_name,
            name=_xml(result["name"]),
            time=f"{elapsed:.3f}",
        )
        if result["status"] == PASSED:
            continue
        lines = [
            f"{item['assertion']}: expected {_xml(item['expected'])}, actual {_xml(item['actual'])}"
            for item in result.get("failedAssertions", [])
        ] + [f"{item['assertion']}: {item['reason']}" for item in result.get("unproven", [])]
        if error := result.get("error"):
            place = f" (line {error['line']})" if error.get("line") else ""
            lines.append(f"error{place}: {error['message']}")
        lines += [
            f"{item['line']}:{item['column']} {item['id']} {item['message']}"
            for item in result.get("compileErrors", [])
        ]
        ElementTree.SubElement(
            element,
            "failure" if result["status"] == FAILED else "error",
            message=_xml(lines[0]),
        ).text = _xml("\n".join(lines))
    for case in run.not_run():
        element = ElementTree.SubElement(
            suite, "testcase", classname=suite_name, name=_xml(_redact(case.name)), time="0.000"
        )
        ElementTree.SubElement(element, "skipped", message=_xml(run.stop_reason or "Not run."))
    suite.set("time", f"{seconds:.3f}")
    content = ElementTree.tostring(suite, encoding="utf-8", xml_declaration=True)
    try:
        target.parent.mkdir(parents=True, exist_ok=True)
        write_new_file(target, lambda output: output.write(content))
        data["junitPath"] = redact_path(target)
    except (OSError, ValueError) as error:
        # The report is the only record of this run, so a late file error must not discard it.
        data["junitError"] = local_file_error(error, str(target))
