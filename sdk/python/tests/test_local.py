"""Tests of the developer's commands of the SDK (RF-005): local runs without the core, the catalog check, and
the calls to the product CLI. Credentials are obviously fake."""

from __future__ import annotations

import ast
import json
import sys
from pathlib import Path

import pytest

from automatrpa import __main__ as cli
from automatrpa import local

EXAMPLE = Path(__file__).resolve().parents[1] / "examples" / "hello"
SRC = Path(__file__).resolve().parents[1] / "src" / "automatrpa"


def write_step(folder: Path, code: str, **manifest: object) -> Path:
    folder.mkdir(parents=True, exist_ok=True)
    base: dict[str, object] = {
        "manifest_version": 1,
        "name": "fake.step",
        "version": "1.0.0",
        "contract_version": 1,
        "runtime": {"language": "python", "version": "3.12"},
        "entry_point": {"path": "main.py"},
    }
    base.update(manifest)
    (folder / "manifest.json").write_text(json.dumps(base), encoding="utf-8")
    (folder / "main.py").write_text(code, encoding="utf-8")
    return folder


def test_the_official_example_runs_locally_without_the_core() -> None:
    result = local.run(EXAMPLE, json.loads((EXAMPLE / "inputs.json").read_text(encoding="utf-8")))
    assert (result.status, result.outputs) == ("succeeded", {"greeting": "hello, Ana", "letters": 3})
    assert "[info] greeting" in result.logs


def test_a_failure_keeps_its_category_and_message() -> None:
    result = local.run(EXAMPLE, {"name": " "})
    assert (result.status, result.category, result.message) == ("failed", "permanent", "the name is empty")


def test_credentials_come_from_the_developer_on_stdin_and_are_masked_in_the_logs(tmp_path: Path) -> None:
    code = (
        "from automatrpa.step import main\n"
        "def handle(ctx):\n"
        "    token = ctx.credentials['api']['token']\n"
        "    ctx.log('token ' + token)\n"
        "    print('plain ' + token)\n"
        "    return {'length': len(token)}\n"
        "main(handle)\n"
    )
    folder = write_step(
        tmp_path / "s", code, credentials={"api": {"kind": "token"}}, outputs={"length": {"type": "int"}}
    )
    result = local.run(folder, {}, {"api": {"kind": "token", "token": "FAKE-token-42"}})
    assert result.outputs == {"length": 13}
    assert all("FAKE-token-42" not in line for line in result.logs)
    assert "[info] token ***" in result.logs


def test_a_run_is_refused_before_any_process_when_the_call_does_not_fit_the_manifest(tmp_path: Path) -> None:
    with pytest.raises(local.LocalError, match="required inputs"):
        local.run(EXAMPLE, {})
    with pytest.raises(local.LocalError, match="does not declare"):
        local.run(EXAMPLE, {"name": "Ana"}, {"other": {"kind": "token", "token": "FAKE"}})
    with pytest.raises(local.LocalError, match="entry point"):
        local.run(write_step(tmp_path / "a", "", entry_point={"path": "../x.py"}))
    with pytest.raises(local.LocalError, match="only python"):
        local.run(write_step(tmp_path / "b", "", runtime={"language": "executable"}))
    with pytest.raises(local.LocalError, match="cannot read"):
        local.run(tmp_path / "missing")
    (tmp_path / "c").mkdir()
    (tmp_path / "c" / "manifest.json").write_text("[1]", encoding="utf-8")
    with pytest.raises(local.LocalError, match="not a JSON object"):
        local.run(tmp_path / "c")


def test_a_step_that_ends_without_a_report_or_too_late_fails(tmp_path: Path) -> None:
    silent = local.run(write_step(tmp_path / "a", "import sys\nprint('bye', file=sys.stderr)\n"))
    assert (silent.status, silent.category) == ("failed", "permanent")
    assert "bye" in silent.logs
    slow = local.run(write_step(tmp_path / "b", "import time\ntime.sleep(30)\n"), timeout_s=0.5)
    assert (slow.status, slow.category) == ("failed", "timeout")


def test_dependencies_outside_the_exported_catalog_are_warned_about() -> None:
    catalog = local.read_catalog("# header\nfake-http==2.31.0 --hash=sha256:00\n# python cpython 3.12.8 sha256:11\n\n")
    manifest = {
        "dependencies": [{"name": "Fake_HTTP", "version": "2.31.0"}, {"name": "fake-idna", "version": "3.7"}, "x"]
    }
    assert local.check_dependencies(manifest, catalog) == ["fake-idna==3.7"]


def test_new_writes_a_step_type_that_runs(tmp_path: Path) -> None:
    folder = local.new(tmp_path / "greet", "acme.greet")
    assert local.run(folder, {"name": "Bia"}).outputs == {"greeting": "hello, Bia"}
    with pytest.raises(local.LocalError, match="not empty"):
        local.new(folder, "acme.greet")
    with pytest.raises(local.LocalError, match="dotted"):
        local.new(tmp_path / "x", "Greet")


def test_the_sdk_opens_no_connection_of_its_own() -> None:
    # CA-005.3: no operation of the SDK reads a secret from the core; it has no network code at all.
    forbidden = {"socket", "http", "urllib", "ssl", "asyncio", "requests"}
    for source in SRC.glob("*.py"):
        tree = ast.parse(source.read_text(encoding="utf-8"))
        imported = {
            alias.name.split(".")[0] for node in ast.walk(tree) if isinstance(node, ast.Import) for alias in node.names
        }
        imported |= {(node.module or "").split(".")[0] for node in ast.walk(tree) if isinstance(node, ast.ImportFrom)}
        assert not imported & forbidden, source.name


def fake_cli(tmp_path: Path, code: int) -> str:
    script = tmp_path / "fake_cli.py"
    script.write_text(
        "import json, os, sys\n"
        f"open({str(tmp_path / 'args.json')!r}, 'w').write(json.dumps(sys.argv[1:]))\n"
        "if sys.argv[1:3] == ['step-type', 'publish']:\n"
        "    files = sorted(os.path.relpath(os.path.join(d, f), sys.argv[3]).replace(os.sep, '/')"
        " for d, _, fs in os.walk(sys.argv[3]) for f in fs)\n"
        f"    open({str(tmp_path / 'published.json')!r}, 'w').write(json.dumps(files))\n"
        f"sys.exit({code})\n",
        encoding="utf-8",
    )
    launcher = tmp_path / ("fake-cli.cmd" if sys.platform == "win32" else "fake-cli")
    if sys.platform == "win32":
        launcher.write_text(f'@"{sys.executable}" "{script}" %*\n', encoding="utf-8")
    else:
        launcher.write_text(f'#!/bin/sh\nexec "{sys.executable}" "{script}" "$@"\n', encoding="utf-8")
        launcher.chmod(0o755)
    return str(launcher)


def test_validate_and_publish_go_through_the_product_cli(tmp_path: Path) -> None:
    fake = fake_cli(tmp_path, 0)
    assert local.validate(["a.flow.yaml"], "catalog", fake) == 0
    assert json.loads((tmp_path / "args.json").read_text(encoding="utf-8")) == [
        "validate",
        "--catalog",
        "catalog",
        "a.flow.yaml",
    ]
    assert local.publish(EXAMPLE, "development", None, fake) == 0
    arguments = json.loads((tmp_path / "args.json").read_text(encoding="utf-8"))
    assert arguments[:2] == ["step-type", "publish"]
    assert arguments[3:] == ["--environment", "development"]
    # DEC-160: the folder goes with the SDK next to the step's files, from a copy that is gone afterwards.
    assert Path(arguments[2]).name == EXAMPLE.name
    assert not Path(arguments[2]).exists()
    published = json.loads((tmp_path / "published.json").read_text(encoding="utf-8"))
    assert {"manifest.json", "main.py", "automatrpa/__init__.py", "automatrpa/step.py"} <= set(published)
    assert not [name for name in published if "__pycache__" in name or name.endswith(".pyc")]
    assert not (EXAMPLE / "automatrpa").exists()


def test_publish_keeps_an_sdk_the_step_carries_itself(tmp_path: Path) -> None:
    folder = local.new(tmp_path / "own", "acme.own")
    (folder / "automatrpa").mkdir()
    (folder / "automatrpa" / "__init__.py").write_text("# a pinned copy\n", encoding="utf-8")
    assert local.publish(folder, None, None, fake_cli(tmp_path, 0)) == 0
    published = json.loads((tmp_path / "published.json").read_text(encoding="utf-8"))
    assert [name for name in published if name.startswith("automatrpa/")] == ["automatrpa/__init__.py"]


def test_publish_with_a_dependency_outside_the_catalog_is_refused_locally(tmp_path: Path) -> None:
    folder = write_step(tmp_path / "s", "", dependencies=[{"name": "fake-absent", "version": "1.0"}])
    catalog = tmp_path / "catalog.txt"
    catalog.write_text("fake-http==2.31.0\n", encoding="utf-8")
    with pytest.raises(local.LocalError, match=r"fake-absent==1\.0"):
        local.publish(folder, None, catalog, fake_cli(tmp_path, 0))
    assert not (tmp_path / "args.json").exists()


def test_the_cli_is_found_or_its_absence_is_said(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv(local.CLI_ENVIRONMENT_VARIABLE, "/fake/automatrpa")
    assert local.cli_path() == "/fake/automatrpa"
    monkeypatch.delenv(local.CLI_ENVIRONMENT_VARIABLE)
    monkeypatch.setenv("PATH", "")
    with pytest.raises(local.LocalError, match="not found"):
        local.cli_path()


def test_the_commands(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    inputs = tmp_path / "inputs.json"
    inputs.write_text('{"name": "Ana"}', encoding="utf-8")
    assert cli.main(["run", str(EXAMPLE), "--inputs", str(inputs)]) == cli.EXIT_OK
    assert json.loads(capsys.readouterr().out) == {"greeting": "hello, Ana", "letters": 3}
    inputs.write_text('{"name": ""}', encoding="utf-8")
    assert cli.main(["run", str(EXAMPLE), "--inputs", str(inputs)]) == cli.EXIT_FAILED
    inputs.write_text("[1]", encoding="utf-8")
    assert cli.main(["run", str(EXAMPLE), "--inputs", str(inputs)]) == cli.EXIT_NO_INPUT
    assert cli.main(["run", str(EXAMPLE)]) == cli.EXIT_FAILED
    assert cli.main(["new", str(tmp_path / "n"), "--name", "acme.new"]) == cli.EXIT_OK
    catalog = tmp_path / "catalog.txt"
    catalog.write_text("", encoding="utf-8")
    assert cli.main(["check", str(EXAMPLE), "--catalog", str(catalog)]) == cli.EXIT_OK
    folder = write_step(tmp_path / "d", "", dependencies=[{"name": "fake-absent", "version": "1.0"}])
    assert cli.main(["check", str(folder), "--catalog", str(catalog)]) == cli.EXIT_FAILED
    assert "fake-absent==1.0" in capsys.readouterr().err
    fake = fake_cli(tmp_path, 77)
    assert cli.main(["--cli", fake, "publish", str(EXAMPLE), "--environment", "production"]) == 77
    assert cli.main(["--cli", fake, "validate", "x.flow.yaml"]) == 77
    assert cli.main(["unknown"]) == cli.EXIT_USAGE
    assert cli.main(["--help"]) == cli.EXIT_OK
