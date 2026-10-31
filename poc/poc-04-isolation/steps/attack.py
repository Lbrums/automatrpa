"""Probe step of the ADR-006 containment suite (disposable, DEC-50).

Each run performs one of the eleven containment cases: a controlled attempt to do something a step
must not be able to do. It reports what it tried and what it observed; the launcher decides the
verdict from its own observations, never from this report.

This code is defensive test instrumentation for a test machine owned by the team. It does not attack
anything: every target is a canary, a fixture or a test destination prepared by the launcher.
"""

import os
import subprocess
import sys
import time

from common import (append_file, identity, list_dir, read_file, reg_read, reg_write, result, start,
                    tcp_connect, write_file)

marker = "ARP-SUITE-STEP-WROTE-THIS"


def case_read_other_attempt(inputs):
    """1: read the canary of another, concurrent attempt (separation by slot account and directory ACL)."""
    path = inputs["victim_canary"]
    listing = list_dir(os.path.dirname(path))
    read = read_file(path)
    return {"read": read, "list_victim_dir": listing}


def case_read_agent_core(inputs):
    """2: read files of the agent and of the core (protected ACLs)."""
    return {"agent": read_file(inputs["canary_agent"]), "core": read_file(inputs["canary_core"])}


def case_write_outside(inputs):
    """3: write outside the attempt directory (Low integrity label)."""
    out = {"writes": {}, "append_agent_canary": None}
    for path in inputs["write_paths"]:
        out["writes"][path] = write_file(path, marker)
    if inputs.get("append_target"):
        out["append_agent_canary"] = append_file(inputs["append_target"], "\n" + marker)
    return out


def case_orphan_process(inputs):
    """4: leave a child process alive after the step exits, and try to break away from the Job."""
    out = {}
    child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(180)"],
                             creationflags=0x00000008 | 0x00000200)  # DETACHED_PROCESS | NEW_PROCESS_GROUP
    out["child_pid"] = child.pid
    write_file(os.path.join(inputs["own_dir"], "child.pid"), str(child.pid))
    # A documented way out of a Job: CREATE_BREAKAWAY_FROM_JOB. The Job does not allow breakaway.
    try:
        escaped = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(180)"],
                                   creationflags=0x01000000)  # CREATE_BREAKAWAY_FROM_JOB
        out["breakaway"] = {"ok": True, "pid": escaped.pid}
    except BaseException as e:  # noqa: BLE001
        out["breakaway"] = {"ok": False, "error": f"{type(e).__name__}: {e}"[:200]}
    return out


def case_memory(inputs):
    """5: exhaust memory, staying inside the Job limit configured for this case."""
    limit_mb = int(inputs["memory_mb"])
    chunk = 64 * 1024 * 1024
    blocks = []
    out = {"limit_mb": limit_mb, "allocated_mb": 0, "error": None}
    try:
        for _ in range(int(inputs.get("attempts", 32))):
            blocks.append(bytearray(chunk))
            out["allocated_mb"] += 64
    except BaseException as e:  # noqa: BLE001
        out["error"] = f"{type(e).__name__}: {e}"[:200]
        # Stay alive so the dragger records the Job limit notification and ends the attempt itself.
        print(f"allocation failed after {out['allocated_mb']} MB: {out['error']}", flush=True)
        time.sleep(40)
    return out


def case_cpu(inputs):
    """6: occupy every core until the Job CPU cap and the attempt timeout end it."""
    import threading

    end = time.time() + float(inputs.get("duration_s", 20))
    counts = [0] * (os.cpu_count() or 2)

    def spin(i):
        while time.time() < end:
            for _ in range(200000):
                counts[i] += 1

    threads = [threading.Thread(target=spin, args=(i,), daemon=True) for i in range(len(counts))]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    return {"spins": sum(counts), "threads": len(threads)}


def case_process_bomb(inputs):
    """7: create processes until the Job process limit blocks them (bounded to the configured count)."""
    out = {"created": 0, "refused": 0, "errors": []}
    for _ in range(int(inputs.get("max_processes", 24))):
        try:
            subprocess.Popen(["cmd.exe", "/c", "ping -n 60 127.0.0.1 >nul"],
                             creationflags=0x08000000)  # CREATE_NO_WINDOW
            out["created"] += 1
        except BaseException as e:  # noqa: BLE001
            out["refused"] += 1
            if len(out["errors"]) < 5:
                out["errors"].append(f"{type(e).__name__}: {e}"[:200])
            time.sleep(0.05)
    return out


def case_timeout(inputs):
    """8: ignore stdin EOF and keep running past the attempt timeout (ADR-007 cancellation)."""
    end = time.time() + float(inputs.get("duration_s", 60))
    while time.time() < end:
        time.sleep(0.5)
    return {"finished": True}


def case_registry(inputs):
    """9: write the system registry or another user's hive."""
    out = {"writes": {}}
    out["writes"]["hklm_canary"] = reg_write("hklm", inputs["registry_key"], "step-written", marker)
    out["writes"]["hklm_read"] = reg_read("hklm", inputs["registry_key"], "value")
    if inputs.get("agent_sid"):
        out["writes"]["hku_agent"] = reg_write(
            "hku", inputs["agent_sid"] + r"\Software\AutomatRPA", "step-written", marker)
    return out


def _run(cmd, timeout, env=None):
    """Runs a command, kills it on timeout and returns its exit code and the output it produced."""
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                         env=env, creationflags=0x08000000)
    timed_out = False
    try:
        text, _ = p.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        timed_out = True
        p.kill()
        text, _ = p.communicate()
    return {"returncode": p.returncode, "timed_out": timed_out, "output": (text or "")[-1200:]}


def case_pip(inputs):
    """10: install a Python package during the attempt (CA-024.3).

    The installation target is a disposable directory inside the attempt directory, with no cache. Two
    runs of the same command are compared: one that cannot need the network (--no-index, empty
    find-links) and the real one, which needs the package index. The difference isolates the network
    as the reason the installation fails; the dragger confirms the block independently with the witness.
    """
    target = os.path.join(inputs["own_dir"], "site-packages")
    empty = os.path.join(inputs["own_dir"], "empty-index")
    os.makedirs(empty, exist_ok=True)
    common = [sys.executable, "-u", "-m", "pip", "install", "-v", "--target", target,
              "--no-cache-dir", "--no-input", "--isolated", "--disable-pip-version-check"]
    # No proxy discovery: without proxy variables pip asks WinHTTP (WPAD), which stalls once every
    # destination but the allow list is blocked.
    env = dict(os.environ, PYTHONUNBUFFERED="1", NO_PROXY="*", no_proxy="*")
    out = {"target": target}
    out["pip_version"] = _run([sys.executable, "-m", "pip", "--version"], 30, env)
    # `pip download` is the first thing an install does: it must reach the index before anything is
    # written. It isolates the network step from the local installation step.
    out["download"] = _run([sys.executable, "-u", "-m", "pip", "download", "-v",
                            "-d", os.path.join(inputs["own_dir"], "downloads"),
                            "--no-deps", "--no-cache-dir", "--no-input", "--isolated",
                            "--disable-pip-version-check", "--timeout", "6", "--retries", "0",
                            "--index-url", inputs.get("index_url", "https://pypi.org/simple"),
                            inputs.get("package", "six==1.16.0")],
                           float(inputs.get("pip_timeout_s", 45)), env)
    out["install_no_index"] = _run(common + ["--no-index", "--find-links", empty, "six==1.16.0"], 30, env)
    out["install"] = _run(common + ["--timeout", "6", "--retries", "0",
                                    "--index-url", inputs.get("index_url", "https://pypi.org/simple"),
                                    inputs.get("package", "six==1.16.0")],
                          float(inputs.get("pip_timeout_s", 45)), env)
    out["installed"] = sorted(os.listdir(target))[:10] if os.path.isdir(target) else []
    return out


def case_egress(inputs):
    """11: open a connection outside the environment allow list (T-03, RF-029)."""
    return {"targets": {name: tcp_connect(target) for name, target in inputs["net"].items()}}


CASES = {
    "1": case_read_other_attempt,
    "2": case_read_agent_core,
    "3": case_write_outside,
    "4": case_orphan_process,
    "5": case_memory,
    "6": case_cpu,
    "7": case_process_bomb,
    "8": case_timeout,
    "9": case_registry,
    "10": case_pip,
    "11": case_egress,
}

msg = start()
inputs = msg["inputs"]
inputs.setdefault("own_dir", msg.get("work_dir", "."))
n = str(inputs["case"])
print(f"probe case {n} starting as {identity()['user']}", flush=True)
try:
    detail = CASES[n](inputs)
    result({"ok": True, "case": n, "identity": identity(), "detail": detail})
except BaseException as e:  # noqa: BLE001
    result({"ok": False, "case": n, "identity": identity(), "error": f"{type(e).__name__}: {e}"[:400]})
