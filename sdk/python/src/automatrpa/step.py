"""The step side of the step contract (ADR-007 Part 2, DEC-69, DEC-89; docs/architecture/step-contract.md).

A step is a Python file whose entry point calls :func:`main` with its handler::

    from automatrpa.step import StepContext, TransientError, main

    def handle(ctx: StepContext) -> dict[str, object]:
        ctx.log("calling the service", attempt=ctx.attempt_number)
        return {"status": "ok"}

    if __name__ == "__main__":
        main(handle)

The SDK reads ``start`` from stdin, answers ``hello``, sends heartbeats on its own, turns the handler's return
value into ``result`` and its exceptions into ``error``: :class:`TransientError` and :class:`PermanentError` keep
their category (RF-003, Q-ST.2); any other exception is permanent. ``cancel`` sets :attr:`StepContext.cancelled`;
stdin closing means stop now. Inputs and credentials arrive only on stdin (RF-011).
"""

from __future__ import annotations

import contextlib
import io
import json
import os
import sys
import threading
import time
import traceback
from collections.abc import Callable, Iterable, Mapping, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import IO, Any, NoReturn

from . import __version__
from .values import IDENTIFIER, RELATIVE_PATH, ContractValueError, encode

__all__ = [
    "PROTOCOL_VERSION",
    "CancelledError",
    "CatalogBrowser",
    "Credential",
    "PermanentError",
    "StepContext",
    "StepError",
    "TransientError",
    "main",
    "run",
]

PROTOCOL_VERSION = 1
SDK_NAME = "automatrpa-python"
LOG_LEVELS = ("debug", "info", "warning", "error")

# Exit codes. The agent decides the outcome from the messages; these only help someone reading a process list.
EXIT_OK = 0
EXIT_FAILED = 1
EXIT_BAD_START = 2


class StepError(Exception):
    """A failure the step reports. Raise one of the two subclasses."""

    category = "permanent"

    def __init__(self, message: str, details: Mapping[str, Any] | None = None) -> None:
        super().__init__(message)
        self.message = message
        self.details = dict(details or {})


class TransientError(StepError):
    """A failure that may pass on a retry: a service that is down, a timeout of a call (RF-003)."""

    category = "transient"


class PermanentError(StepError):
    """A failure a retry cannot fix: invalid input, a refused operation (RF-003)."""

    category = "permanent"


class CancelledError(Exception):
    """Raised by :meth:`StepContext.raise_if_cancelled` once the agent asked the step to stop."""


@dataclass(frozen=True)
class Credential:
    """A credential the step declared (RF-011, CA-004.7): its kind and fields, as in the start message.

    The value never shows in ``repr`` or ``str``. Never log it or write it to a file."""

    name: str
    kind: str
    _fields: Mapping[str, str] = field(repr=False)

    def __getitem__(self, key: str) -> str:
        return self._fields[key]

    def get(self, key: str, default: str | None = None) -> str | None:
        return self._fields.get(key, default)

    def __str__(self) -> str:
        return f"Credential({self.name}, {self.kind})"


@dataclass(frozen=True)
class CatalogBrowser:
    """A browser of the homologated catalog that the agent expanded for this attempt (RF-013): a folder the step
    reads and runs, never writes. ``automatrpa.browser`` launches it."""

    name: str
    version: str
    path: Path


class _Channel:
    """Protocol lines on stdout, each one written whole under a lock, after the attempt marker."""

    def __init__(self, out: IO[str], marker: str) -> None:
        self._out = out
        self._marker = marker
        self.lock = threading.Lock()
        self.last_sent = time.monotonic()

    def send(self, message: Mapping[str, Any]) -> None:
        line = self._marker + " " + json.dumps(message, ensure_ascii=False, separators=(",", ":")) + "\n"
        with self.lock:
            self._out.write(line)
            self._out.flush()
            self.last_sent = time.monotonic()

    def write_plain(self, text: str) -> None:
        with self.lock:
            self._out.write(text)
            self._out.flush()


class _PlainLines:
    """Stands in for ``sys.stdout`` while the step runs: ``print`` output is held until the end of the line and
    then written whole, so a heartbeat from another thread never lands in the middle of it (a stdout line is a
    log line, ADR-007 Part 2)."""

    def __init__(self, channel: _Channel) -> None:
        self._channel = channel
        self._pending = threading.local()

    def write(self, text: str) -> int:
        pending: str = getattr(self._pending, "text", "") + text
        cut = pending.rfind("\n") + 1
        if cut:
            self._channel.write_plain(pending[:cut])
        self._pending.text = pending[cut:]
        return len(text)

    def flush(self) -> None:
        pending: str = getattr(self._pending, "text", "")
        if pending:
            self._pending.text = ""
            self._channel.write_plain(pending + "\n")

    def isatty(self) -> bool:
        return False

    @property
    def encoding(self) -> str:
        return "utf-8"


_ANY: Any = object()  # no expected value: the write is unconditional


class StepContext:
    """What the handler gets: the attempt's context, its inputs and credentials, and the ways to talk to the
    agent while it runs."""

    def __init__(self, start: Mapping[str, Any], channel: _Channel, cancel: threading.Event) -> None:
        context = start["context"]
        self.run_id: str = context["run_id"]
        self.step_run_id: str = context["step_run_id"]
        self.attempt_id: str = context["attempt_id"]
        self.attempt_number: int = context["attempt_number"]
        self.step_type: str = context["step_type"]
        self.step_version: str = context["step_version"]
        self.work_dir = Path(context["work_dir"])
        self.timeout_ms: int = context["timeout_ms"]
        self.heartbeat_interval_ms: int = context["heartbeat_interval_ms"]
        # RF-014, CA-014.4: folders outside the attempt directory that the environment allows the file steps to use.
        self.allowed_paths: tuple[Path, ...] = tuple(Path(p) for p in context.get("allowed_paths") or ())
        # RF-013, CA-013.4: the browsers of the homologated catalog the step type depends on, by name.
        self.browsers: Mapping[str, CatalogBrowser] = {
            str(b["name"]): CatalogBrowser(str(b["name"]), str(b["version"]), Path(b["path"]))
            for b in context.get("browsers") or ()
        }
        self.inputs: Mapping[str, Any] = dict(start.get("inputs") or {})
        self.credentials: Mapping[str, Credential] = {
            name: Credential(name, str(value.get("kind", "")), {k: v for k, v in value.items() if k != "kind"})
            for name, value in (start.get("credentials") or {}).items()
        }
        self._channel = channel
        self._cancel = cancel
        self._started = time.monotonic()
        self._artifacts: list[dict[str, Any]] = []
        self._state: dict[str, dict[str, Any]] = {}

    # -- talking to the agent -------------------------------------------------------------------------------

    def log(self, message: str, *, level: str = "info", **fields: Any) -> None:
        """A structured log line of the attempt (RNF-006). Fields must be JSON values of the contract."""
        if level not in LOG_LEVELS:
            raise ValueError(f"log level must be one of {', '.join(LOG_LEVELS)}")
        payload: dict[str, Any] = {"type": "log", "level": level, "message": str(message)}
        if fields:
            payload["fields"] = encode(fields, "log fields")
        self._channel.send(payload)

    def progress(self, fraction: float | None = None, message: str | None = None) -> None:
        """Progress shown with the attempt: a fraction from 0 to 1, a message, or both."""
        payload: dict[str, Any] = {"type": "progress"}
        if fraction is not None:
            if not 0 <= fraction <= 1:
                raise ValueError("progress fraction must be between 0 and 1")
            payload["fraction"] = fraction
        if message is not None:
            payload["message"] = message[:1000]
        self._channel.send(payload)

    # -- cancel and time ------------------------------------------------------------------------------------

    @property
    def cancelled(self) -> bool:
        """True once the agent sent ``cancel`` or closed stdin. Stop soon: the grace period is short."""
        return self._cancel.is_set()

    def wait_cancelled(self, seconds: float) -> bool:
        """Sleeps up to ``seconds``, waking early on cancel; returns whether the step was cancelled."""
        return self._cancel.wait(seconds)

    def raise_if_cancelled(self) -> None:
        """Raises :class:`CancelledError` when the step should stop; the SDK then ends without a result."""
        if self._cancel.is_set():
            raise CancelledError

    def time_left(self) -> float:
        """Seconds left before the attempt's time limit (RF-003)."""
        return max(0.0, self.timeout_ms / 1000 - (time.monotonic() - self._started))

    # -- files ----------------------------------------------------------------------------------------------

    def path(self, relative: str) -> Path:
        """The absolute path of a file in the attempt directory, the only place a step may write (ADR-006)."""
        if RELATIVE_PATH.fullmatch(relative) is None:
            raise ValueError(f"{relative!r} is not a path inside the attempt directory")
        return self.work_dir.joinpath(*relative.split("/"))

    def artifact(self, relative: str, *, name: str | None = None, media_type: str | None = None) -> dict[str, Any]:
        """The value of an ``artifact`` output: a file the step wrote in its attempt directory."""
        if not self.path(relative).is_file():
            raise PermanentError(f"the artifact file {relative} does not exist")
        value: dict[str, Any] = {"path": relative}
        if name is not None:
            value["name"] = name
        if media_type is not None:
            value["media_type"] = media_type
        return value

    def keep(self, relative: str, *, name: str | None = None, media_type: str | None = None) -> None:
        """Keeps a file that is not an output, such as a screenshot or a trace, with the attempt."""
        self._artifacts.append(self.artifact(relative, name=name, media_type=media_type))

    def table(self, relative: str, rows: Iterable[Sequence[Any]]) -> dict[str, Any]:
        """Writes the rows of a ``table`` output as JSON lines, one array per row in column order, and returns
        its value (RF-010, DEC-39). The core checks the rows against the manifest's columns; ``None`` is an empty
        cell. The lines are compact JSON; a table is always a file, whatever its size (CA-010.3)."""
        target = self.path(relative)
        target.parent.mkdir(parents=True, exist_ok=True)
        count = 0
        with target.open("w", encoding="utf-8", newline="\n") as out:
            for row in rows:
                encoded = encode(list(row), f"{relative} row {count + 1}")
                out.write(json.dumps(encoded, ensure_ascii=False, separators=(",", ":")))
                out.write("\n")
                count += 1
        return {"path": relative, "row_count": count}

    def set_state(self, name: str, value: Any, *, expected: Any = _ANY) -> None:
        """Writes the persistent variable ``name`` of the flow when the step succeeds (RF-028). With ``expected``,
        the write happens only if the current value is that one; otherwise the step fails as permanent and the
        value stays as it was (CA-028.3). The flow must declare the variable. A retry may write again, so a step
        type that writes state declares whether it is idempotent (DEC-22)."""
        write: dict[str, Any] = {"value": encode(value, f"state {name}")}
        if expected is not _ANY:
            write["expected"] = encode(expected, f"state {name} expected")
        self._state[name] = write

    @property
    def extra_artifacts(self) -> list[dict[str, Any]]:
        return list(self._artifacts)

    @property
    def state_writes(self) -> dict[str, dict[str, Any]]:
        return dict(self._state)


Handler = Callable[[StepContext], Mapping[str, Any] | None]


def _outputs(returned: object) -> dict[str, Any]:
    if returned is None:
        return {}
    if not isinstance(returned, Mapping):
        raise PermanentError(f"the step returned {type(returned).__name__}; return a mapping of outputs")
    outputs: dict[str, Any] = {}
    for name, value in returned.items():
        if not isinstance(name, str) or IDENTIFIER.fullmatch(name) is None:
            raise PermanentError(f"{name!r} is not a valid output name")
        try:
            outputs[name] = encode(value, name)
        except ContractValueError as error:
            raise PermanentError(str(error)) from error
    return outputs


def _utf8(stream: object) -> None:
    """The contract's lines are UTF-8 on every platform: a process's own streams follow the console code page on
    Windows (cp1252 on most servers), which cannot write every character and garbles what it reads. stderr gets
    replacement characters rather than an error, so a log line never fails the step."""
    if isinstance(stream, io.TextIOWrapper) and stream.encoding.replace("-", "").lower() != "utf8":
        with contextlib.suppress(OSError, ValueError):
            stream.reconfigure(encoding="utf-8", errors="replace" if stream is sys.stderr else "strict")


def run(
    handler: Handler,
    *,
    stdin: IO[str] | None = None,
    stdout: IO[str] | None = None,
    stderr: IO[str] | None = None,
    stop_now: Callable[[int], object] = os._exit,
) -> int:
    """Runs one attempt of ``handler`` over the step contract and returns the process exit code.

    The streams default to the process's own; tests pass others. ``stop_now`` ends the process when stdin
    closes while the handler runs ("stop now", ADR-007 Part 2)."""
    if stdin is None and stdout is None and stderr is None:
        for stream in (sys.stdin, sys.stdout, sys.stderr):
            _utf8(stream)
    stdin = stdin if stdin is not None else sys.stdin
    stdout = stdout if stdout is not None else sys.stdout
    stderr = stderr if stderr is not None else sys.stderr

    try:
        start = json.loads(stdin.readline())
        if not isinstance(start, dict) or start.get("type") != "start" or not isinstance(start.get("marker"), str):
            raise ValueError("the first line is not a start message")
    except ValueError as error:
        stderr.write(f"automatrpa: no start message on stdin: {error}\n")
        return EXIT_BAD_START

    channel = _Channel(stdout, start["marker"])
    channel.send(
        {"type": "hello", "protocol_version": PROTOCOL_VERSION, "sdk": {"name": SDK_NAME, "version": __version__}}
    )
    if start.get("protocol_version") != PROTOCOL_VERSION:
        channel.send(
            {
                "type": "error",
                "category": "permanent",
                "message": f"the agent speaks step protocol version {start.get('protocol_version')}; "
                f"this SDK speaks {PROTOCOL_VERSION}",
            }
        )
        return EXIT_FAILED

    cancel = threading.Event()
    finished = threading.Event()
    try:
        context = StepContext(start, channel, cancel)
    except (KeyError, TypeError, AttributeError) as error:
        channel.send(
            {"type": "error", "category": "permanent", "message": f"the start message is incomplete: {error!r}"}
        )
        return EXIT_FAILED

    def watch_stdin() -> None:
        for line in stdin:
            try:
                message = json.loads(line)
            except ValueError:
                continue
            if isinstance(message, dict) and message.get("type") == "cancel":
                cancel.set()
        cancel.set()
        if not finished.is_set():
            stop_now(EXIT_FAILED)

    def beat() -> None:
        interval = max(context.heartbeat_interval_ms, 10) / 1000
        while not finished.wait(interval / 4):
            if time.monotonic() - channel.last_sent >= interval:
                channel.send({"type": "heartbeat"})

    threading.Thread(target=watch_stdin, name="automatrpa-stdin", daemon=True).start()
    threading.Thread(target=beat, name="automatrpa-heartbeat", daemon=True).start()

    replaced = stdout is sys.stdout
    if replaced:
        sys.stdout = _PlainLines(channel)
    try:
        try:
            returned = handler(context)
            message: dict[str, Any] = {"type": "result", "outputs": _outputs(returned)}
            if context.extra_artifacts:
                message["artifacts"] = context.extra_artifacts
            if context.state_writes:
                message["state"] = context.state_writes
        except CancelledError:
            return EXIT_OK
        except StepError as error:
            message = {"type": "error", "category": error.category, "message": error.message[:16384]}
            if error.details:
                with contextlib.suppress(ContractValueError):
                    message["details"] = encode(error.details, "details")
        except Exception as error:  # noqa: BLE001 - any other failure of step code is permanent (RF-003)
            traceback.print_exc(file=stderr)
            message = {"type": "error", "category": "permanent", "message": f"{type(error).__name__}: {error}"[:16384]}
        if message["type"] == "error" and context.extra_artifacts:
            # Evidence of the failure, such as the page's screenshot, stays with the attempt (RF-013, CA-013.3).
            message["artifacts"] = context.extra_artifacts
        if replaced:
            sys.stdout.flush()
        finished.set()  # the agent closes stdin once it has the report: that is not a stop request
        channel.send(message)
        return EXIT_OK if message["type"] == "result" else EXIT_FAILED
    finally:
        finished.set()
        if replaced:
            sys.stdout = stdout


def main(handler: Handler) -> NoReturn:
    """The entry point of a step: runs ``handler`` once and exits.

    The exit skips the interpreter's shutdown: the SDK's stdin thread is still blocked reading the pipe, and on
    Windows the shutdown can wait on that read until the agent ends the process at the end of its grace period
    (CA-004.4). The report is sent and the streams are flushed first.
    """
    code = run(handler)
    for stream in (sys.stdout, sys.stderr):
        with contextlib.suppress(OSError, ValueError):
            stream.flush()
    os._exit(code)
