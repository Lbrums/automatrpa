"""Unit tests of the step runtime (RF-004, ADR-007 Part 2, DEC-89). The conformance suite that runs the SDK as a
real process under the agent is tests/AutomatRpa.Agent.Tests/StepConformanceTests.cs (CA-004.1)."""

from __future__ import annotations

import io
import json
import os
import sys
import threading
import time
from collections.abc import Callable, Mapping
from decimal import Decimal
from pathlib import Path
from typing import Any

import pytest

from automatrpa import step
from automatrpa.step import CancelledError, PermanentError, StepContext, TransientError

MARKER = "0123456789abcdef0123456789abcdef"
FAKE_TOKEN = "FAKE-token-not-a-secret"


def start_message(work_dir: Path, **overrides: Any) -> dict[str, Any]:
    message: dict[str, Any] = {
        "type": "start",
        "protocol_version": 1,
        "marker": MARKER,
        "context": {
            "run_id": "run-1",
            "step_run_id": "step-1",
            "attempt_id": "attempt-1",
            "attempt_number": 2,
            "step_type": "test.unit",
            "step_version": "1.0.0",
            "work_dir": str(work_dir),
            "timeout_ms": 60000,
            "heartbeat_interval_ms": 50,
        },
        "inputs": {"value": "hello", "amount": "10.50"},
        "credentials": {"auth": {"kind": "token", "token": FAKE_TOKEN}},
    }
    message.update(overrides)
    return message


class Agent:
    """The agent's side for one in-process run: a real pipe for stdin (so the SDK blocks reading it, as under the
    agent), stdout collected as text."""

    def __init__(self, start: Mapping[str, Any] | str) -> None:
        read_fd, write_fd = os.pipe()
        self.stdin = os.fdopen(read_fd, "r", encoding="utf-8")
        self._writer = os.fdopen(write_fd, "w", encoding="utf-8")
        self.stdout = io.StringIO()
        self.stderr = io.StringIO()
        self.stopped: list[int] = []
        self.send_line(start if isinstance(start, str) else json.dumps(start))

    def send_line(self, line: str) -> None:
        self._writer.write(line + "\n")
        self._writer.flush()

    def close_stdin(self) -> None:
        if not self._writer.closed:
            self._writer.close()

    def run(self, handler: step.Handler) -> int:
        try:
            return step.run(
                handler, stdin=self.stdin, stdout=self.stdout, stderr=self.stderr, stop_now=self.stopped.append
            )
        finally:
            self.close_stdin()

    def messages(self) -> list[dict[str, Any]]:
        found = []
        for line in self.stdout.getvalue().splitlines():
            if line.startswith(MARKER + " "):
                found.append(json.loads(line[len(MARKER) + 1 :]))
        return found

    def plain_lines(self) -> list[str]:
        return [line for line in self.stdout.getvalue().splitlines() if not line.startswith(MARKER)]


@pytest.fixture
def work_dir(tmp_path: Path) -> Path:
    return tmp_path


def test_hello_is_the_first_protocol_line_and_result_carries_encoded_outputs(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))

    def handle(ctx: StepContext) -> dict[str, object]:
        ctx.log("working", attempt=ctx.attempt_number)
        ctx.progress(0.5, "half")
        return {"echo": ctx.inputs["value"], "total": Decimal(ctx.inputs["amount"]) * 2, "count": 3}

    assert agent.run(handle) == 0
    messages = agent.messages()
    assert messages[0] == {
        "type": "hello",
        "protocol_version": 1,
        "sdk": {"name": "automatrpa-python", "version": "0.1.0"},
    }
    assert {"type": "log", "level": "info", "message": "working", "fields": {"attempt": 2}} in messages
    assert {"type": "progress", "fraction": 0.5, "message": "half"} in messages
    assert messages[-1] == {"type": "result", "outputs": {"echo": "hello", "total": "21.00", "count": 3}}


def test_context_exposes_the_attempt_and_masks_credentials_in_repr(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))
    seen: dict[str, object] = {}

    def handle(ctx: StepContext) -> None:
        seen.update(
            run=ctx.run_id,
            step=ctx.step_run_id,
            attempt=ctx.attempt_id,
            kind=ctx.step_type,
            version=ctx.step_version,
            work_dir=ctx.work_dir,
            token=ctx.credentials["auth"]["token"],
            missing=ctx.credentials["auth"].get("x"),
            text=f"{ctx.credentials['auth']} {ctx.credentials['auth']!r}",
            left=ctx.time_left(),
        )

    assert agent.run(handle) == 0
    assert (seen["run"], seen["step"], seen["attempt"], seen["kind"], seen["version"]) == (
        "run-1",
        "step-1",
        "attempt-1",
        "test.unit",
        "1.0.0",
    )
    assert seen["work_dir"] == work_dir
    assert (seen["token"], seen["missing"]) == (FAKE_TOKEN, None)
    assert FAKE_TOKEN not in str(seen["text"])
    assert 0 < float(str(seen["left"])) <= 60
    assert agent.messages()[-1] == {"type": "result", "outputs": {}}


@pytest.mark.parametrize(
    ("raised", "category", "message"),
    [
        (TransientError("service busy", {"retry_after_s": 5}), "transient", "service busy"),
        (PermanentError("bad input"), "permanent", "bad input"),
        (KeyError("nope"), "permanent", "KeyError: 'nope'"),
    ],
)
def test_exceptions_become_error_messages_with_only_step_categories(
    work_dir: Path, raised: Exception, category: str, message: str
) -> None:
    agent = Agent(start_message(work_dir))

    def handle(ctx: StepContext) -> None:
        raise raised

    assert agent.run(handle) == 1
    last = agent.messages()[-1]
    assert (last["type"], last["category"], last["message"]) == ("error", category, message)
    if isinstance(raised, TransientError):
        assert last["details"] == {"retry_after_s": 5}


def test_error_details_without_a_contract_encoding_are_dropped(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))

    def handle(ctx: StepContext) -> None:
        raise TransientError("busy", {"ratio": 0.5})

    assert agent.run(handle) == 1
    assert "details" not in agent.messages()[-1]


@pytest.mark.parametrize(
    ("returned", "reason"),
    [
        (["not", "a", "mapping"], "return a mapping of outputs"),
        ({"Bad-Name": 1}, "is not a valid output name"),
        ({"ratio": 0.5}, "a float has no contract type"),
    ],
)
def test_outputs_without_a_contract_encoding_fail_as_permanent(work_dir: Path, returned: object, reason: str) -> None:
    agent = Agent(start_message(work_dir))
    assert agent.run(lambda ctx: returned) == 1  # type: ignore[arg-type,return-value]
    last = agent.messages()[-1]
    assert (last["type"], last["category"]) == ("error", "permanent")
    assert reason in last["message"]


def test_another_protocol_version_is_answered_with_hello_then_a_permanent_error(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir, protocol_version=2))
    assert agent.run(lambda ctx: None) == 1
    hello, error = agent.messages()
    assert hello["type"] == "hello"
    assert (error["category"], "version 2" in error["message"]) == ("permanent", True)


@pytest.mark.parametrize("first_line", ["not json", '{"type":"cancel","grace_ms":1}', "[]"])
def test_a_missing_start_message_ends_without_any_protocol_line(work_dir: Path, first_line: str) -> None:
    agent = Agent(first_line)
    assert agent.run(lambda ctx: None) == step.EXIT_BAD_START
    assert agent.messages() == []
    assert "no start message" in agent.stderr.getvalue()


def test_an_incomplete_start_message_fails_as_permanent(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir, context={"run_id": "r"}))
    assert agent.run(lambda ctx: None) == 1
    assert "incomplete" in agent.messages()[-1]["message"]


def test_heartbeats_flow_while_the_handler_is_busy(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))

    def handle(ctx: StepContext) -> None:
        time.sleep(0.4)

    assert agent.run(handle) == 0
    assert sum(1 for m in agent.messages() if m["type"] == "heartbeat") >= 3


def test_cancel_sets_cancelled_and_a_cancelled_step_ends_without_a_result(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))
    observed: list[bool] = []

    def handle(ctx: StepContext) -> None:
        observed.append(ctx.cancelled)
        threading.Timer(0.05, agent.send_line, ['{"type":"cancel","reason":"requested","grace_ms":1000}']).start()
        agent.send_line("garbage that is not json")
        observed.append(ctx.wait_cancelled(5))
        ctx.raise_if_cancelled()

    assert agent.run(handle) == 0
    assert observed == [False, True]
    assert {m["type"] for m in agent.messages()} <= {"hello", "heartbeat"}
    assert agent.stopped == []


def test_stdin_closing_while_the_step_runs_means_stop_now(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))

    def handle(ctx: StepContext) -> None:
        agent.close_stdin()
        ctx.wait_cancelled(5)
        time.sleep(0.05)

    agent.run(handle)
    assert agent.stopped == [1]


def test_stdin_closing_after_the_result_is_not_a_stop(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))
    assert agent.run(lambda ctx: {"done": True}) == 0
    time.sleep(0.1)
    assert agent.stopped == []


def test_tables_and_artifacts_are_files_in_the_attempt_directory(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))

    def handle(ctx: StepContext) -> dict[str, object]:
        rows = ctx.table("out/rows.jsonl", [("a", 1, Decimal("1.50")), ("b", 2, None)])
        ctx.path("shot.png").write_bytes(b"fake")
        ctx.keep("shot.png", name="screen", media_type="image/png")
        return {"rows": rows, "report": ctx.artifact("shot.png")}

    assert agent.run(handle) == 0
    result = agent.messages()[-1]
    assert result["outputs"] == {"rows": {"path": "out/rows.jsonl", "row_count": 2}, "report": {"path": "shot.png"}}
    assert result["artifacts"] == [{"path": "shot.png", "name": "screen", "media_type": "image/png"}]
    lines = (work_dir / "out" / "rows.jsonl").read_text(encoding="utf-8").splitlines()
    assert [json.loads(line) for line in lines] == [["a", 1, "1.50"], ["b", 2, None]]


def test_state_writes_travel_with_the_result_and_only_with_a_success(work_dir: Path) -> None:
    # RF-028: plain and conditional writes, in the value encoding; the core applies them with the result.
    agent = Agent(start_message(work_dir))

    def handle(ctx: StepContext) -> dict[str, object]:
        ctx.set_state("last_id", 42)
        ctx.set_state("total", Decimal("1.50"), expected=Decimal("1.00"))
        ctx.set_state("first", "x", expected=None)
        return {}

    assert agent.run(handle) == 0
    assert agent.messages()[-1]["state"] == {
        "last_id": {"value": 42},
        "total": {"value": "1.50", "expected": "1.00"},
        "first": {"value": "x", "expected": None},
    }

    failing = Agent(start_message(work_dir))

    def fail(ctx: StepContext) -> dict[str, object]:
        ctx.set_state("last_id", 43)
        raise PermanentError("refused")

    assert failing.run(fail) == 1
    assert "state" not in failing.messages()[-1]


@pytest.mark.parametrize("relative", ["../outside", "/abs", ".hidden", "a//b", "a/../b"])
def test_paths_cannot_leave_the_attempt_directory(work_dir: Path, relative: str) -> None:
    agent = Agent(start_message(work_dir))
    failures: list[str] = []

    def handle(ctx: StepContext) -> None:
        try:
            ctx.path(relative)
        except ValueError as error:
            failures.append(str(error))

    agent.run(handle)
    assert len(failures) == 1


def test_a_missing_artifact_file_fails_as_permanent(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))
    assert agent.run(lambda ctx: {"report": ctx.artifact("nothing.txt")}) == 1
    assert "does not exist" in agent.messages()[-1]["message"]


def test_log_and_progress_check_their_arguments(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))
    problems: list[str] = []

    def handle(ctx: StepContext) -> None:
        calls: list[Callable[[], None]] = [lambda: ctx.log("x", level="fatal"), lambda: ctx.progress(1.5)]
        for call in calls:
            try:
                call()
            except ValueError as error:
                problems.append(str(error))
        ctx.progress(message="m" * 2000)
        ctx.log("plain")

    agent.run(handle)
    assert len(problems) == 2
    progress = next(m for m in agent.messages() if m["type"] == "progress")
    assert progress == {"type": "progress", "message": "m" * 1000}
    assert {"type": "log", "level": "info", "message": "plain"} in agent.messages()


def test_print_output_is_written_as_whole_plain_lines(work_dir: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    agent = Agent(start_message(work_dir))
    monkeypatch.setattr(sys, "stdout", agent.stdout)

    def handle(ctx: StepContext) -> None:
        print("first part ", end="")
        assert not sys.stdout.isatty()
        assert sys.stdout.encoding == "utf-8"
        time.sleep(0.2)  # heartbeats go out meanwhile and must not split the line
        print("and the rest")
        print("no newline at the end", end="")

    code = step.run(handle, stdin=agent.stdin, stdout=agent.stdout, stderr=agent.stderr, stop_now=agent.stopped.append)
    agent.close_stdin()
    assert code == 0
    assert sys.stdout is agent.stdout
    assert agent.plain_lines() == ["first part and the rest", "no newline at the end"]
    assert agent.messages()[-1]["type"] == "result"


def test_cancelled_is_raised_only_after_cancel(work_dir: Path) -> None:
    agent = Agent(start_message(work_dir))

    def handle(ctx: StepContext) -> dict[str, object]:
        ctx.raise_if_cancelled()
        return {"ok": True}

    assert agent.run(handle) == 0
    assert issubclass(CancelledError, Exception)


def test_main_exits_with_the_run_code_without_the_interpreter_shutdown(monkeypatch: pytest.MonkeyPatch) -> None:
    exits: list[int] = []

    def exit_now(code: int) -> None:
        exits.append(code)
        raise SystemExit(code)

    monkeypatch.setattr(step, "run", lambda handler: 7)
    monkeypatch.setattr(os, "_exit", exit_now)
    with pytest.raises(SystemExit):
        step.main(lambda ctx: None)
    assert exits == [7]


def test_the_process_streams_are_switched_to_utf8_whatever_the_code_page() -> None:
    import io

    from automatrpa import step

    raw = io.BytesIO()
    stream = io.TextIOWrapper(raw, encoding="cp1252")
    step._utf8(stream)
    stream.write("\u2554 caf\u00e9")
    stream.flush()
    assert raw.getvalue().decode("utf-8") == "\u2554 caf\u00e9"
    step._utf8(io.StringIO())  # not a byte stream: left as it is
