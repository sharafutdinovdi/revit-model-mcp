"""revit_test_tool orchestrates compile-code, run-tool and execute-code against a fake add-in."""

import asyncio
import base64
import copy
import hashlib
import json
import xml.etree.ElementTree as ElementTree
from pathlib import Path

import pytest
from mcp.server.mcpserver.exceptions import ToolError
from test_actions import action_server

from revit_model_mcp import tool_tests
from revit_model_mcp.artifact_download import finish_response
from revit_model_mcp.revit_channel import (
    JobPickupTimeoutError,
    ResponseTimeoutError,
    RevitChannelError,
)
from revit_model_mcp.tool_tests import ToolTestCase

CODE = 'return new { count = 2, name = "A" };'
HASH = "a" * 64
BINDING = "c" * 64
RUN_COMMANDS = {"run-tool", "execute-code"}


def compiled(**data):
    return {
        "success": True,
        "command": "compile-code",
        "processId": 42,
        "elapsedMs": 12,
        "data": {
            "compiled": True,
            "entryValid": True,
            "compilationHash": HASH,
            "errors": [],
            "scriptWarnings": [],
            **data,
        },
    }


def not_compiled():
    return compiled(
        compiled=False,
        errors=[{"line": 3, "column": 7, "id": "CS0103", "message": "The name 'x' does not exist"}],
    )


def ran(success=True, error=None, **data):
    return {
        "success": success,
        **({"error": error} if error else {}),
        "processId": 42,
        "data": {
            "dryRun": True,
            "rolledBack": True,
            "committed": False,
            "executionStarted": True,
            "title": "Tower",
            "compilationHash": HASH,
            "blastRadius": {"added": 1, "modified": 0, "deleted": 0},
            "documentReceipts": [{"outcome": "rolledBack"}],
            "profile": {"executeMs": 250.0},
            "returnValue": {"count": 2, "name": "A", "rows": [{"width": 1.0004}]},
            **data,
        },
    }


def challenge(token="token-1"):
    return {
        "success": True,
        "command": "run-tool",
        "data": {
            "needsConfirmation": True,
            "confirmToken": token,
            "confirmationText": "Run count_tool?",
        },
    }


def running():
    return {"status": "running", "jobId": "f" * 32, "message": "Poll revit_jobs."}


class Suite:
    """A fake add-in with scripted responses, and the tool under test."""

    def __init__(self, *runs, compile_response=None, tool=None, job=None):
        self.server, execute, self.host = action_server()
        self.runs = list(runs)
        self.compile_response = compile_response or compiled()
        self.tool = {"name": "count_tool", "revision": "rev-1", "code": CODE, **(tool or {})}
        self.stored = {"tool": self.tool, "toolBinding": BINDING}
        if "tests" in self.tool:
            self.stored["testsHash"] = hashlib.sha256(self.tool["tests"].encode()).hexdigest()
        self.job = job
        self.jobs = []
        execute.side_effect = self.execute

    async def execute(self, job, *_args, **_limits):
        self.jobs.append(job)
        response = {
            "get-tool": lambda: {"success": True, "data": self.stored},
            "compile-code": lambda: self.compile_response,
            "jobs": lambda: self.job,
        }.get(job.command, lambda: self.runs.pop(0) if self.runs else ran())()
        if isinstance(response, Exception):
            raise ToolError(str(response)) from response
        response = copy.deepcopy(response)
        return finish_response(response)

    def call(self, tool="revit_test_tool", **arguments):
        response = asyncio.run(self.server.call_tool(tool, arguments))
        return json.loads(
            response[0].text if isinstance(response, list) else response.content[0].text
        )

    def inline(self, *cases, **arguments):
        return self.call(code=CODE, cases=list(cases), **arguments)

    def sent(self, *commands):
        return [job.payload for job in self.jobs if job.command in commands]


def only(response):
    (case,) = response["data"]["cases"]
    return case


def assertions(case, key="failedAssertions"):
    return [item["assertion"] for item in case.get(key, [])]


def test_passing_case_reports_measurements_and_always_dry_runs():
    suite = Suite()
    response = suite.inline(
        {
            "name": "counts",
            "expect": {
                "compiled": True,
                "success": True,
                "max_script_warnings": 0,
                "max_seconds": 1,
                "blast_radius": {"added": {"min": 1, "max": 1}, "deleted": {"max": 0}},
                "result": [
                    {"path": "$.count", "equals": 2},
                    {"path": "$['name']", "equals": "A"},
                    {"path": "$.rows[0].width", "equals": 1, "tolerance": 0.001},
                ],
            },
        }
    )
    data = response["data"]
    assert response["success"] is True
    assert data["status"] == "passed"
    assert data["totals"] == {"cases": 1, "passed": 1, "failed": 0, "uncertain": 0, "notRun": 0}
    assert "does not undo file" in data["note"]
    case = only(response)
    assert (case["compileMs"], case["executeMs"]) == (12, 250.0)
    assert case["scriptWarnings"] == []
    assert case["blastRadius"]["added"] == 1
    (payload,) = suite.sent("execute-code")
    assert payload["dryRun"] is True
    assert payload["code"] == CODE
    assert payload["confirmToken"] is None


@pytest.mark.parametrize(
    ("expect", "assertion", "expected", "actual"),
    [
        ({"result": [{"path": "$.count", "equals": 3}]}, "result $.count", 3, 2),
        ({"result": [{"path": "$.count", "equals": True}]}, "result $.count", True, 2),
        ({"blast_radius": {"added": {"max": 0}}}, "blast_radius.added", {"max": 0}, 1),
        ({"max_seconds": 0.1}, "max_seconds", 0.1, 0.25),
        ({"success": False}, "success", False, True),
        ({"error_contains": "boom"}, "success", False, True),
    ],
)
def test_failed_assertion_reports_expected_and_actual(expect, assertion, expected, actual):
    response = Suite().inline({"name": "case", "expect": expect})
    case = only(response)
    assert response["data"]["status"] == case["status"] == "failed"
    assert case["failedAssertions"] == [
        {"assertion": assertion, "expected": expected, "actual": actual}
    ]


def test_missing_result_path_is_a_failure():
    case = only(
        Suite().inline(
            {"name": "case", "expect": {"result": [{"path": "$.rows[4]", "equals": None}]}}
        )
    )
    assert case["status"] == "failed"
    assert case["failedAssertions"][0]["missing"] is True


def test_script_error_carries_the_mapped_line():
    failure = ran(
        False,
        "Wall is missing.",
        exceptionType="System.InvalidOperationException",
        stackTrace="at Script.Execute in submitted.cs:line 4",
        returnValue=None,
    )
    case = only(Suite(failure).inline({"name": "case"}))
    assert case["status"] == "failed"
    assert case["error"]["line"] == 4
    assert case["error"]["message"] == "Wall is missing."
    expected = {"name": "case", "expect": {"error_contains": "missing"}}
    assert only(Suite(failure).inline(expected))["status"] == "passed"
    other = {"name": "case", "expect": {"error_contains": "locked"}}
    assert assertions(only(Suite(failure).inline(other))) == ["error_contains"]


def test_compile_error_fails_without_running_and_can_be_expected():
    suite = Suite(compile_response=not_compiled())
    case = only(suite.inline({"name": "case"}))
    assert case["status"] == "failed"
    assert case["compileErrors"][0]["line"] == 3
    assert suite.sent(*RUN_COMMANDS) == []
    expected = {"name": "case", "expect": {"compiled": False, "error_contains": "CS0103"}}
    assert only(suite.inline(expected))["status"] == "passed"


@pytest.mark.parametrize("limit", [0, 1])
def test_script_warnings_are_limited(limit):
    suite = Suite(compile_response=compiled(scriptWarnings=[{"id": "loop"}]))
    case = only(
        suite.inline(
            {"name": "case", "compile_only": True, "expect": {"max_script_warnings": limit}}
        )
    )
    assert case["status"] == ("passed" if limit else "failed")


def test_expected_argument_refusal_is_proven_without_a_transaction():
    refusal = {"success": False, "error": "args.count is required.", "data": None}
    case = {"name": "case", "expect": {"error_contains": "args.count"}}
    assert only(Suite(refusal).call(name="count_tool", cases=[case]))["status"] == "passed"
    assert only(Suite(refusal).call(name="count_tool", cases=[{"name": "case"}]))["status"] == (
        "failed"
    )


def without(field):
    response = ran()
    del response["data"][field]
    return response


@pytest.mark.parametrize(
    ("response", "expect", "assertion"),
    [
        (without("rolledBack"), {}, "rollback"),
        (ran(rolledBack=False), {}, "rollback"),
        (ran(documentReceipts=[{"outcome": "unknown"}]), {}, "rollback"),
        (ran(committed=True), {"result": [{"path": "$.count", "equals": 9}]}, "rollback"),
        (without("dryRun"), {}, "success"),
        (ran(compilationHash="b" * 64), {}, "compiled"),
        (without("profile"), {"max_seconds": 1}, "max_seconds"),
        (without("blastRadius"), {"blast_radius": {"added": {"max": 5}}}, "blast_radius.added"),
        (without("returnValue"), {"result": [{"path": "$", "equals": None}]}, "result $"),
        (
            ran(
                False,
                "The script did not run because document protection is unavailable.",
                executionStarted=None,
            ),
            {"error_contains": "protection"},
            "success",
        ),
        (
            ran(False, "Could not start the action transaction.", executionStarted=None),
            {"error_contains": "transaction"},
            "success",
        ),
        (
            ran(
                False,
                "Cancelled",
                exceptionType="System.Threading.Tasks.TaskCanceledException",
                cancelled=True,
            ),
            {"success": False},
            "success",
        ),
        ({"success": False, "error": "Revit closed the document."}, {"success": False}, "success"),
    ],
)
def test_missing_evidence_is_uncertain_and_never_passed(response, expect, assertion):
    report = Suite(response).inline({"name": "case", "expect": expect})
    case = only(report)
    assert report["data"]["status"] == case["status"] == "uncertain"
    assert assertion in assertions(case, "unproven")


def truncated(full, **response):
    return {
        **ran(
            resultCompleteness={"truncated": True, "reasons": ["inlineSize"]},
            resultArtifact=base64.b64encode(json.dumps(full).encode()).decode(),
            returnValue=None,
        ),
        **response,
    }


def test_truncated_result_uses_the_full_copy():
    case = {"name": "case", "expect": {"result": [{"path": "$.count", "equals": 7}]}}
    assert only(Suite(truncated({"count": 7})).inline(case))["status"] == "passed"


def test_full_result_is_compared_before_redaction_and_never_read_from_the_working_directory(
    tmp_path, monkeypatch
):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    monkeypatch.chdir(tmp_path)
    (tmp_path / "result.json").write_text('{"file": "planted"}', encoding="utf-8")
    secret = r"C:\Clients\Secret\Tower.rvt"
    good = {"name": "case", "expect": {"result": [{"path": "$.file", "equals": secret}]}}
    bad = {"name": "case", "expect": {"result": [{"path": "$.file", "equals": "planted"}]}}
    assert only(Suite(truncated({"file": secret})).inline(good))["status"] == "passed"
    failed = only(Suite(truncated({"file": secret})).inline(bad))
    assert failed["failedAssertions"][0]["actual"] == "Tower.rvt"


SKIP = {"what": "wall 7", "reason": "No geometry."}


@pytest.mark.parametrize(
    "response",
    [
        ran(returnValue={"count": 2, "skippedCount": 1}),
        ran(returnValue={"count": 2, "levels": [{"skipped": [SKIP]}]}),
        ran(returnValue={"count": 2, "partial": True}),
        ran(resultCompleteness={"truncated": True}),
        {**ran(), "partial": True, "skipped": [SKIP], "skippedCount": 1},
        truncated({"count": 2, "skippedCount": 3}),
        truncated({"count": 2}, partial=True, skipped=[SKIP], skippedCount=1),
    ],
)
def test_incomplete_result_is_uncertain_and_the_marker_stays_in_the_report(response):
    expect = {"result": [{"path": "$.count", "equals": 2}]}
    case = only(Suite(response).inline({"name": "case", "expect": expect}))
    assert case["status"] == "uncertain"
    assert "complete" in assertions(case, "unproven")
    assert case["skippedCount"] >= 1


def test_unknown_outcome_stops_the_suite_and_lists_the_rest():
    suite = Suite(ResponseTimeoutError("No response in time."))
    response = suite.inline({"name": "first"}, {"name": "second"})
    assert only(response)["status"] == "uncertain"
    assert response["data"]["totals"]["notRun"] == 1
    assert response["skippedCount"] == 1
    assert response["skipped"][0]["what"] == "case second"
    assert "outcome is unknown" in response["data"]["stopReason"]
    assert len(suite.sent("execute-code")) == 1


def test_first_channel_error_is_reported_as_an_error():
    suite = Suite(compile_response=RevitChannelError("Revit is not running."))
    with pytest.raises(ToolError, match="Revit is not running"):
        suite.inline({"name": "case"})


def test_running_job_is_polled_to_its_result():
    suite = Suite(running(), job=ran())
    assert only(suite.inline({"name": "case"}))["status"] == "passed"
    (poll,) = suite.sent("jobs")
    assert poll["fetchJobId"] == "f" * 32


class Clock:
    """A clock that each response moves forward."""

    def __init__(self, monkeypatch, suite, **seconds):
        self.now = 0.0
        self.timeouts = []
        monkeypatch.setattr(tool_tests, "monotonic", lambda: self.now)
        execute = suite.execute

        async def timed(job, timeout, *rest, **limits):
            self.timeouts.append((job.command, timeout))
            self.now += seconds.get(job.command.replace("-", "_"), 0)
            return await execute(job, timeout, *rest, **limits)

        suite.server, fake, suite.host = action_server()
        fake.side_effect = timed


def test_one_deadline_covers_compile_run_and_polling(monkeypatch):
    suite = Suite(running(), job=running())
    clock = Clock(monkeypatch, suite, compile_code=10, execute_code=5, jobs=10)
    case = only(suite.inline({"name": "case"}, timeout_seconds=30))
    assert case["status"] == "uncertain"
    assert case["jobId"] == "f" * 32
    assert clock.timeouts == [
        ("compile-code", 30),
        ("execute-code", 20),
        ("jobs", 15),
        ("jobs", 5),
    ]
    assert [poll["waitSeconds"] for poll in suite.sent("jobs")] == [10, 0]


def test_slow_compile_leaves_no_time_to_run(monkeypatch):
    suite = Suite()
    Clock(monkeypatch, suite, compile_code=30)
    case = only(suite.inline({"name": "case"}, timeout_seconds=30))
    assert case["status"] == "uncertain"
    assert suite.sent("execute-code") == []


TWO_PROCESSES = [
    {"processId": 42, "documents": [{"title": "Tower", "documentId": "doc:a"}]},
    {"processId": 43, "documents": [{"title": "Bridge", "documentId": "doc:b"}]},
]


def test_model_cases_need_an_exact_target_before_anything_compiles():
    suite = Suite()
    suite.host.list_revit_instances.return_value = TWO_PROCESSES
    with pytest.raises(ToolError, match="exact document ID"):
        suite.inline({"name": "case"}, document="Tower")
    assert suite.jobs == []
    assert only(suite.inline({"name": "case"}, document="doc:b"))["status"] == "passed"
    assert {
        payload["targetProcessId"] for payload in suite.sent("compile-code", "execute-code")
    } == {43}
    compile_only = {"name": "case", "compile_only": True}
    assert only(suite.inline(compile_only, document="Tower"))["status"] == "passed"


def test_each_run_names_the_definition_that_was_read():
    suite = Suite()
    suite.call(name="count_tool", cases=[{"name": "one"}, {"name": "two"}])
    assert [run["toolBinding"] for run in suite.sent("run-tool")] == [BINDING, BINDING]


def test_model_cases_do_not_run_without_a_definition_identity():
    suite = Suite()
    del suite.stored["toolBinding"]
    with pytest.raises(ToolError, match="Nothing ran"):
        suite.call(name="count_tool", cases=[{"name": "case"}])
    assert suite.sent("compile-code", "run-tool") == []


def test_rewritten_stored_cases_do_not_run():
    original = json.dumps([{"name": "case", "args": {"path": r"C:\Clients\Tower.rvt"}}])
    suite = Suite(tool={"tests": original})
    suite.tool["tests"] = json.dumps([{"name": "case", "args": {"path": "Tower.rvt"}}])
    with pytest.raises(ToolError, match="original test cases"):
        suite.call(name="count_tool")
    assert suite.sent("compile-code", "run-tool") == []
    response = suite.call("revit_get_tool", name="count_tool")
    assert "do not save" in response["warnings"][0]


def test_stored_cases_run_with_original_paths_and_are_shown_redacted(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    path = r"C:\Clients\Tower.rvt"
    suite = Suite(tool={"tests": json.dumps([{"name": "case", "args": {"file": path}}])})
    assert suite.call(name="count_tool")["data"]["status"] == "passed"
    assert json.loads(suite.sent("run-tool")[0]["toolArgs"]) == {"file": path}
    response = suite.call("revit_get_tool", name="count_tool")
    assert "Clients" not in json.dumps(response)
    assert "do not save" in response["warnings"][0]


def test_confirmation_keeps_finished_cases_and_resumes_with_the_token():
    suite = Suite(challenge())
    cases = [
        {"name": "compiles", "compile_only": True},
        {"name": "runs", "args": {"count": 1}},
        {"name": "runs again", "args": {"count": 2}},
    ]
    first = suite.call(name="count_tool", cases=cases)
    assert first["data"]["status"] == "needs_confirmation"
    assert first["data"]["needsConfirmation"] is True
    assert first["data"]["confirmToken"] == "token-1"
    assert first["data"]["confirmationText"] == "Run count_tool?"
    assert [case["name"] for case in first["data"]["cases"]] == ["compiles"]

    second = suite.call(name="count_tool", cases=cases, confirm_token="token-1")
    assert second["data"]["status"] == "passed"
    assert [case["name"] for case in second["data"]["cases"]] == [
        "compiles",
        "runs",
        "runs again",
    ]
    runs = suite.sent("run-tool")
    assert [(json.loads(run["toolArgs"])["count"], run["confirmToken"]) for run in runs] == [
        (1, None),
        (1, "token-1"),
        (2, None),
    ]
    assert all(run["dryRun"] is True for run in runs)
    assert len(suite.sent("compile-code")) == 1


def test_token_is_refused_for_changed_cases_and_after_use():
    suite = Suite(challenge())
    suite.call(name="count_tool", cases=[{"name": "case"}])
    changed = [{"name": "case", "args": {"count": 5}}]
    with pytest.raises(ToolError, match="does not match a pending test run"):
        suite.call(name="count_tool", cases=changed, confirm_token="token-1")
    with pytest.raises(ToolError, match="does not match a pending test run"):
        suite.call(name="count_tool", cases=[{"name": "case"}], confirm_token="token-1")
    assert len(suite.sent("run-tool")) == 1


@pytest.mark.parametrize("change", [{"timeout_seconds": 60}, {"junit_path": "other"}])
def test_token_is_bound_to_the_timeout_and_the_report(tmp_path, change):
    suite = Suite(challenge())
    arguments = {
        "name": "count_tool",
        "cases": [{"name": "case"}],
        "junit_path": str(tmp_path / "one" / "report.xml"),
    }
    suite.call(**arguments)
    if "junit_path" in change:
        change = {"junit_path": str(tmp_path / "two" / "report.xml")}
    with pytest.raises(ToolError, match="does not match a pending test run"):
        suite.call(**{**arguments, **change}, confirm_token="token-1")
    assert list(tmp_path.iterdir()) == []


def test_stored_cases_run_unless_inline_cases_replace_them():
    stored = json.dumps([{"name": "stored"}])
    suite = Suite(tool={"tests": stored})
    response = suite.call(name="count_tool")
    assert only(response)["name"] == "stored"
    assert response["data"]["revision"] == "rev-1"
    assert only(suite.call(name="count_tool", cases=[{"name": "inline"}]))["name"] == "inline"
    with pytest.raises(ToolError, match="no stored test cases"):
        Suite().call(name="count_tool")


def test_unknown_tool_response_is_returned_unchanged():
    suite = Suite()

    async def missing(*_args):
        return {"success": False, "error": "Tool not found."}

    suite.execute = missing
    server, execute, _ = action_server()
    execute.side_effect = missing
    suite.server = server
    assert suite.call(name="count_tool")["error"] == "Tool not found."


def test_compile_only_cases_pass_under_the_read_only_lock():
    locked = {"success": False, "error": "Read-only mode is on.", "errorCode": "read_only"}
    suite = Suite(locked, locked)
    response = suite.inline(
        {"name": "runs"}, {"name": "compiles", "compile_only": True}, {"name": "runs too"}
    )
    assert [case["status"] for case in response["data"]["cases"]] == [
        "uncertain",
        "passed",
        "uncertain",
    ]
    assert response["data"]["totals"]["notRun"] == 0


def test_stop_on_failure_runs_nothing_after_the_first_failure():
    failing = {"name": "bad", "expect": {"result": [{"path": "$.count", "equals": 0}]}}
    suite = Suite()
    stopped = suite.inline(failing, {"name": "good"}, stop_on_failure=True)
    assert stopped["data"]["totals"]["notRun"] == 1
    assert stopped["skippedCount"] == 1
    assert len(suite.sent("execute-code")) == 1
    complete = Suite().inline(failing, {"name": "good"})
    assert [case["status"] for case in complete["data"]["cases"]] == ["failed", "passed"]
    assert complete["data"]["status"] == "failed"
    assert "skipped" not in complete


def test_workshared_model_warns_once_about_borrowing():
    workshared = ran(isWorkshared=True)
    response = Suite(workshared, workshared).inline({"name": "one"}, {"name": "two"})
    (warning,) = response["data"]["warnings"]
    assert "borrowed" in warning
    assert "warnings" not in Suite().inline({"name": "one"})["data"]


def test_installed_pack_transaction_wins_with_a_warning():
    suite = Suite(tool={"packTransaction": "group"})
    response = suite.call(name="count_tool", cases=[{"name": "case", "transaction": "auto"}])
    assert suite.sent("run-tool")[0]["transaction"] == "group"
    assert "transaction=group" in response["data"]["warnings"][0]


def test_managed_form_accepts_compile_only_cases():
    suite = Suite(tool={"form": [{"kind": "file"}]})
    with pytest.raises(ToolError, match="managed form"):
        suite.call(name="count_tool", cases=[{"name": "case"}])
    compile_only = [{"name": "case", "compile_only": True}]
    assert suite.call(name="count_tool", cases=compile_only)["data"]["status"] == "passed"


@pytest.mark.parametrize(
    "arguments",
    [
        {},
        {"name": "count_tool", "code": CODE, "cases": [{"name": "case"}]},
        {"code": CODE},
        {"code": CODE, "cases": []},
        {"code": CODE, "cases": [{"name": "case", "args": {"count": 1}}]},
        {"code": CODE, "cases": [{"name": f"case {index}"} for index in range(51)]},
        {"code": CODE, "cases": [{"name": "same"}, {"name": "same"}]},
        {"code": CODE, "cases": [{"name": "case", "commit": True}]},
        {"code": CODE, "cases": [{"name": "case", "expect": {"blast_radius": {"added": {}}}}]},
        {
            "code": CODE,
            "cases": [{"name": "case", "compile_only": True, "expect": {"success": True}}],
        },
        {
            "code": CODE,
            "cases": [{"name": "case", "expect": {"success": True, "error_contains": "x"}}],
        },
        {
            "code": CODE,
            "cases": [{"name": "case", "expect": {"result": [{"path": "count", "equals": 1}]}}],
        },
        {
            "code": CODE,
            "cases": [{"name": "case", "expect": {"result": [{"path": "$..x", "equals": 1}]}}],
        },
    ],
)
def test_invalid_requests_are_refused_before_anything_runs(arguments):
    suite = Suite()
    with pytest.raises(ToolError):
        suite.call(**arguments)
    assert suite.sent("compile-code", *RUN_COMMANDS) == []


def test_junit_report_escapes_text_and_maps_every_status(tmp_path):
    name = 'a <b> & "c" \x01'
    suite = Suite(ran(returnValue="<x>&]]>\x02"), without("rolledBack"))
    target = tmp_path / "new" / "report.xml"
    response = suite.inline(
        {"name": "ok", "compile_only": True},
        {"name": name, "expect": {"result": [{"path": "$", "equals": "y"}]}},
        {"name": "unproven"},
        {"name": "waiting"},
        junit_path=str(target),
    )
    assert Path(response["data"]["junitPath"]) == target.resolve()
    root = ElementTree.fromstring(target.read_bytes())
    counts = {key: root.get(key) for key in ("tests", "failures", "errors", "skipped")}
    assert counts == {"tests": "4", "failures": "1", "errors": "1", "skipped": "1"}
    elements = {element.get("name"): list(element) for element in root}
    assert elements["ok"] == []
    (failure,) = elements['a <b> & "c" \ufffd']
    assert failure.tag == "failure"
    assert "<x>&]]>\ufffd" in failure.text
    assert elements["unproven"][0].tag == "error"
    assert elements["waiting"][0].tag == "skipped"


def test_one_compilation_counts_once(tmp_path):
    suite = Suite(ran(), challenge())
    target = tmp_path / "report.xml"
    arguments = {
        "name": "count_tool",
        "cases": [
            {"name": "first"},
            {"name": "second"},
            {"name": "group", "transaction": "group", "compile_only": True},
        ],
        "junit_path": str(target),
    }
    suite.call(**arguments)
    response = suite.call(**arguments, confirm_token="token-1")
    assert [case["compileMs"] for case in response["data"]["cases"]] == [12, 0, 12]
    assert len(suite.sent("compile-code")) == 2
    assert ElementTree.parse(target).getroot().get("time") == "0.524"


def test_overflowing_tolerance_comparison_fails_and_is_reported(tmp_path):
    target = tmp_path / "report.xml"
    expect = {"result": [{"path": "$", "equals": 10**400, "tolerance": 1}]}
    report = Suite(ran(returnValue=1.5)).inline(
        {"name": "case", "expect": expect}, junit_path=str(target)
    )
    assert only(report)["status"] == "failed"
    assert ElementTree.parse(target).getroot().get("failures") == "1"


@pytest.mark.parametrize(("configured", "expected"), [(None, 30), ("10", 10)])
def test_compile_pickup_is_bound_to_the_case_timeout(monkeypatch, configured, expected):
    from revit_model_mcp import server

    monkeypatch.delenv("REVIT_MCP_PICKUP_TIMEOUT_SECONDS", raising=False)
    if configured:
        monkeypatch.setenv("REVIT_MCP_PICKUP_TIMEOUT_SECONDS", configured)
    pickups = []

    async def execute(_job, _timeout, pickup_timeout_seconds=None):
        pickups.append(pickup_timeout_seconds)
        raise JobPickupTimeoutError("Job was not picked up.")

    monkeypatch.setattr(server.channel, "execute", execute)
    monkeypatch.setattr(server, "host", action_server()[2])
    tool = server.mcp._tool_manager.get_tool("revit_test_tool")
    report = asyncio.run(
        tool.fn(
            code=CODE,
            cases=[ToolTestCase(name="case", compile_only=True)],
            timeout_seconds=30,
        )
    )
    assert pickups == [expected]
    assert only(report)["status"] == "uncertain"


def test_junit_waits_for_the_confirmed_run(tmp_path):
    suite = Suite(challenge())
    target = tmp_path / "report.xml"
    arguments = {
        "name": "count_tool",
        "cases": [{"name": "case"}],
        "junit_path": str(target),
    }
    suite.call(**arguments)
    assert not target.exists()
    suite.call(**arguments, confirm_token="token-1")
    assert target.exists()


def test_junit_never_overwrites_or_leaves_the_output_root(tmp_path, monkeypatch):
    root = tmp_path / "root"
    root.mkdir()
    monkeypatch.setenv("REVIT_MCP_OUTPUT_ROOT", str(root))
    existing = root / "report.xml"
    existing.write_text("keep", encoding="utf-8")
    suite = Suite()
    for path in (existing, tmp_path / "outside.xml", root / "report.txt"):
        with pytest.raises(ToolError):
            suite.inline({"name": "case"}, junit_path=str(path))
    assert suite.jobs == []
    assert existing.read_text(encoding="utf-8") == "keep"


def test_report_and_junit_redact_model_paths(tmp_path, monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    secret = r"C:\Clients\Secret\Tower.rvt"
    suite = Suite(ran(False, f"Cannot open {secret}"), ran(returnValue={"file": secret}))
    suite.runs.append(ran(returnValue={secret: 1}))
    target = tmp_path / "report.xml"
    response = suite.inline(
        {"name": "error"},
        {"name": "result", "expect": {"result": [{"path": "$.file", "equals": "other"}]}},
        {"name": "keys", "expect": {"result": [{"path": "$", "equals": {secret: 2}}]}},
        {"name": "last", "expect": {"success": False}},
        {"name": f"opens {secret}"},
        junit_path=str(target),
    )
    stopping = Suite().inline(
        {"name": "bad", "expect": {"success": False}},
        {"name": f"opens {secret}"},
        stop_on_failure=True,
        junit_path=str(tmp_path / "stopped.xml"),
    )
    assert stopping["skipped"][0]["what"] == "case opens Tower.rvt"
    assert "Clients" not in (tmp_path / "stopped.xml").read_text(encoding="utf-8")
    assert "Tower.rvt" in json.dumps(response)
    assert "Clients" not in json.dumps(response)
    assert "Clients" not in target.read_text(encoding="utf-8")


def test_comparison_hidden_by_redaction_is_uncertain(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    case = {
        "name": "case",
        "expect": {"error_contains": r"C:\Clients\Secret\Tower.rvt"},
    }
    response = {**ran(False, "Cannot open Tower.rvt"), "redactedFields": ["error"]}
    assert only(Suite(response).inline(case))["status"] == "uncertain"


@pytest.mark.parametrize("workstation", [False, True])
def test_redacted_text_never_passes_as_the_original(monkeypatch, workstation):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    secret = r"C:\Secret\Tower.rvt"
    shown = "Tower.rvt" if workstation else secret
    marks = ["returnValue", "error", "errors"] if workstation else []
    errors = [{"line": 1, "id": "CS1", "message": f"open {shown}"}]

    def run(expect, response=None, compile_response=None):
        suite = Suite(response, compile_response=compile_response)
        report = suite.inline({"name": "case", "expect": expect})
        assert "Secret" not in json.dumps(report)
        return only(report)["status"]

    def value(result):
        return {**ran(returnValue=result), "redactedFields": marks}

    wrong = "uncertain" if workstation else "failed"
    whole = {"result": [{"path": "$", "equals": "Tower.rvt"}]}
    nested = {"result": [{"path": "$.path", "equals": "Tower.rvt"}]}
    assert run(whole, value(shown)) == wrong
    assert run(nested, value({"path": shown})) == wrong
    # A number cannot lose text, so it still decides the case.
    assert run({"result": [{"path": "$.n", "equals": 1}]}, value({"n": 1, "p": shown})) == "passed"
    text = {"error_contains": "open Tower.rvt"}
    assert run(text, {**ran(False, f"open {shown}"), "redactedFields": marks}) == wrong
    refused = {**compiled(compiled=False, errors=errors), "redactedFields": marks}
    assert run({"compiled": False, **text}, compile_response=refused) == wrong


def test_paths_with_separators_stay_out_of_the_report(monkeypatch):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    values = [r"C:\Clients (old)\Tower.rvt", "RSN://server/Clients/Tower.rvt"]
    case = {"name": "case", "expect": {"result": [{"path": "$", "equals": "other"}]}}
    report = Suite(truncated(values)).inline(case)
    assert only(report)["failedAssertions"][0]["actual"] == ["Tower.rvt", "Tower.rvt"]


@pytest.mark.parametrize(
    ("value", "expected"),
    [
        (
            r"C:\Models\A.rvt; rollback unverified for D:\Models\B.rvt",
            "A.rvt; rollback unverified for B.rvt",
        ),
        (r"C:\Models\A.rvt and \\srv\share\B.rvt", "A.rvt and B.rvt"),
        (r"C:\Clients, Inc\A.rvt, RSN://srv/Clients/B.rvt", "A.rvt, B.rvt"),
        (r"C:\O'Brien; Sons, Inc\A.rvt", "A.rvt"),
        ("C:\\\\Clients, Inc\\\\A.rvt", "A.rvt"),
        ("\\\\?\\C:\\Clients, Inc\\A.rvt", "A.rvt"),
    ],
)
def test_text_between_paths_survives_redaction(monkeypatch, value, expected):
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    case = {"name": "case", "expect": {"result": [{"path": "$", "equals": "other"}]}}
    report = Suite(ran(returnValue=value)).inline(case)
    assert only(report)["failedAssertions"][0]["actual"] == expected


def test_run_tool_asks_the_add_in_for_a_redacted_confirmation(monkeypatch):
    suite = Suite()
    suite.call(name="count_tool", cases=[{"name": "case"}])
    suite.call("revit_run_tool", name="count_tool", args={})
    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    suite.call(name="count_tool", cases=[{"name": "case"}])
    suite.call("revit_run_tool", name="count_tool", args={})
    assert [run.get("redactPaths") for run in suite.sent("run-tool")] == [None, None, True, True]


@pytest.mark.parametrize("command", ["get-tool", "save-tool"])
def test_replayed_tool_response_hides_the_paths_of_stored_cases(monkeypatch, command):
    from revit_model_mcp import server

    monkeypatch.setenv("REVIT_MCP_REDACT_PATHS", "1")
    text = json.dumps([{"name": "case", "args": {"file": r"C:\Clients\Tower.rvt"}}])

    async def execute(*_args):
        tool = {"name": "count_tool", "tests": text}
        return {"success": True, "command": command, "data": {"tool": tool}}

    monkeypatch.setattr(server.channel, "execute", execute)
    response = asyncio.run(server.revit_jobs(job_id="f" * 32))
    assert response["data"]["tool"]["tests"][0]["args"] == {"file": "Tower.rvt"}
    assert "do not save" in response["warnings"][0]


SAVE = {
    "name": "count_tool",
    "description": "Counts walls.",
    "parameters": {"type": "object"},
    "code": CODE,
}


def save(tool_tests_text=None, **arguments):
    server, execute, _ = action_server()
    tool = {"name": "count_tool", **({"tests": tool_tests_text} if tool_tests_text else {})}
    execute.return_value = finish_response(
        {"success": True, "data": {"tool": tool, "needsConfirmation": True}}
    )
    result = asyncio.run(server.call_tool("revit_save_tool", {**SAVE, **arguments}))
    text = result[0].text if isinstance(result, list) else result.content[0].text
    return execute.await_args.args[0].payload, json.loads(text)


def test_save_sends_cases_as_text_and_returns_them_decoded():
    cases = [{"name": "case", "args": {"label": "Café"}}]
    payload, _ = save("[]", tests=cases)
    assert json.loads(payload["toolTests"]) == cases
    _, response = save(payload["toolTests"], tests=cases)
    assert response["data"]["tool"]["tests"] == cases
    assert "warnings" not in response


def test_save_keeps_or_clears_stored_cases():
    assert "toolTests" not in save()[0]
    assert save(tests=[])[0]["toolTests"] == "[]"


def test_save_warns_when_the_add_in_drops_cases():
    _, response = save(tests=[{"name": "case"}])
    assert "does not store test cases" in response["warnings"][0]


def test_save_refuses_invalid_cases():
    with pytest.raises(ToolError, match="Invalid test cases"):
        save(tests=[{"name": "case", "transaction": "none"}])
    with pytest.raises(ToolError, match="64 KB"):
        save(tests=[{"name": "case", "args": {"text": "x" * 70000}}])


def test_get_tool_returns_stored_cases_as_values():
    suite = Suite(tool={"tests": '[{"name":"case"}]'})
    response = suite.call("revit_get_tool", name="count_tool")
    assert response["data"]["tool"]["tests"] == [{"name": "case"}]
