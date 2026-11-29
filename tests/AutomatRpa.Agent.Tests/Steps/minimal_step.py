"""A minimal step without any SDK (CA-004.2): it speaks the step contract by hand (ADR-007 Part 2, DEC-89).

The mode input picks a behaviour, so one file covers the agent's cases. Standard library only. Test fixture: the
token it prints is fake.
"""
import json
import os
import socket
import subprocess
import sys
import threading
import time


def main() -> int:
    start = json.loads(sys.stdin.readline())
    marker = start["marker"]
    inputs = start.get("inputs", {})
    mode = inputs.get("mode", "echo")
    cancelled = threading.Event()

    def send(message: dict) -> None:
        sys.stdout.write(marker + " " + json.dumps(message) + "\n")
        sys.stdout.flush()

    def watch_stdin() -> None:
        for line in sys.stdin:
            if json.loads(line).get("type") == "cancel":
                cancelled.set()
        cancelled.set()  # stdin closed: stop now

    if mode == "no_hello":
        send({"type": "result", "outputs": {}})
        return 0
    if mode == "garbage":
        send({"type": "hello", "protocol_version": 1})
        sys.stdout.write(marker + " this is not json\n")
        sys.stdout.flush()
        time.sleep(30)
        return 0

    if mode == "late_hello":
        # A slow start: more than the silence limit passes before the hello (DEC-95).
        time.sleep(float(inputs.get("delay", 2)))
        mode = "echo"
    send({"type": "hello", "protocol_version": 2 if mode == "wrong_version" else 1, "sdk": {"name": "none", "version": "0"}})
    if mode == "wrong_version":
        time.sleep(30)
        return 0

    threading.Thread(target=watch_stdin, daemon=True).start()

    if mode == "echo":
        token = start.get("credentials", {}).get("auth", {}).get("token", "")
        send({"type": "log", "level": "info", "message": "token is " + token, "fields": {"attempt": start["context"]["attempt_number"]}})
        send({"type": "progress", "fraction": 0.5, "message": "half"})
        send({"type": "heartbeat"})
        print("a plain stdout line")
        print("a stderr line with " + token, file=sys.stderr)
        sys.stderr.flush()
        sys.stdout.flush()
        with open(os.path.join(start["context"]["work_dir"], "scratch.txt"), "w", encoding="utf-8") as scratch:
            scratch.write("left by the step")
        send({"type": "result", "outputs": {"echo": inputs.get("value"), "work_dir_known": bool(start["context"]["work_dir"]), "leak": token}})
        return 0
    if mode == "error_transient":
        send({"type": "error", "category": "transient", "message": "the fake service said try later"})
        return 0
    if mode == "error_permanent":
        send({"type": "error", "category": "permanent", "message": "the fake service refused the input"})
        return 0
    if mode == "error_secret":
        token = start.get("credentials", {}).get("auth", {}).get("token", "")
        send({"type": "error", "category": "permanent", "message": "login refused for " + token})
        return 0
    if mode == "slow":
        # Heartbeats by hand while it works (CA-004.5): the SDK does this on its own.
        deadline = time.monotonic() + float(inputs.get("seconds", 2))
        while time.monotonic() < deadline:
            send({"type": "heartbeat"})
            time.sleep(0.1)
        send({"type": "result", "outputs": {"done": True}})
        return 0
    if mode == "error_internal":
        send({"type": "error", "category": "internal", "message": "a step may not say internal"})
        return 0
    if mode == "crash":
        return 3
    if mode == "silent":
        time.sleep(30)
        return 0
    if mode in ("busy", "graceful"):
        # Heartbeats until cancelled; graceful exits on cancel, busy ignores it.
        send({"type": "log", "level": "info", "message": "running " + mode})
        while True:
            send({"type": "heartbeat"})
            if cancelled.wait(0.1):
                if mode == "graceful":
                    return 0
                time.sleep(0.1)
    if mode == "environment":
        # What the step sees of its environment (ADR-006, rule 3).
        send({"type": "result", "outputs": {"names": sorted(os.environ.keys()), "temp": os.environ.get("TEMP", ""), "cwd": os.getcwd()}})
        return 0
    if mode == "memory":
        # Holds more memory than the attempt's limit allows (ADR-006, rule 4).
        held = []
        for _ in range(int(inputs.get("mb", 512)) // 16):
            held.append(bytearray(16 * 1024 * 1024))
            send({"type": "heartbeat"})
        send({"type": "result", "outputs": {"held_mb": len(held) * 16}})
        return 0
    if mode == "fill":
        # Writes more into its attempt directory than its disk quota allows (RF-010), then waits to be ended.
        with open("fill.bin", "wb") as out:
            for _ in range(int(inputs.get("mb", 8))):
                out.write(b"\0" * (1024 * 1024))
                out.flush()
                send({"type": "heartbeat"})
        while True:
            time.sleep(0.1)
            send({"type": "heartbeat"})
    if mode == "spawn":
        # Starts more processes at once than the attempt's limit allows.
        children = [subprocess.Popen([sys.executable, "-I", "-c", "import time; time.sleep(30)"]) for _ in range(int(inputs.get("count", 4)))]
        send({"type": "result", "outputs": {"started": len(children)}})
        return 0
    if mode == "orphan":
        # Leaves a process behind, which must end with the attempt (ADR-006, rule 6).
        child = subprocess.Popen([sys.executable, "-I", "-c", "import time; time.sleep(60)"])
        send({"type": "result", "outputs": {"orphan_pid": child.pid}})
        return 0
    if mode == "connect":
        # Opens a TCP connection to each "address:port" it is given (ADR-006, rule 8; RF-029).
        reached = {}
        for target in inputs.get("targets", []):
            host, port = target.rsplit(":", 1)
            try:
                with socket.create_connection((host, int(port)), timeout=10):
                    reached[target] = "connected"
            except OSError as error:
                reached[target] = f"{type(error).__name__}:{getattr(error, 'winerror', None) or error.errno}"
        send({"type": "result", "outputs": {"reached": reached}})
        return 0
    if mode == "identity":
        # Who the step runs as: its user SID and its integrity label (ADR-006, rules 1 and 2).
        shown = subprocess.run(["whoami", "/user", "/groups", "/fo", "csv", "/nh"], capture_output=True, text=True, check=False)
        send({"type": "result", "outputs": {"whoami": shown.stdout, "code": shown.returncode}})
        return 0
    if mode == "user32":
        # Loading user32 connects the process to the window station and desktop it inherits, as a browser does
        # (ADR-006 rule 3, F-10 of PoC-04); without access its initialisation fails.
        import ctypes

        try:
            user32 = ctypes.WinDLL("user32", use_last_error=True)
            window = user32.CreateWindowExW(0, "STATIC", "probe", 0, 0, 0, 1, 1, None, None, None, None)
            result = "window" if window else f"no window:{ctypes.get_last_error()}"
            if window:
                user32.DestroyWindow(window)
        except OSError as error:
            result = f"{type(error).__name__}:{getattr(error, 'winerror', None)}"
        send({"type": "result", "outputs": {"user32": result}})
        return 0
    if mode == "probe":
        # Tries to write a file in each folder it is given and in its own directory (ADR-006, rules 2 and 5).
        written = {}
        for folder in inputs.get("folders", []) + [os.getcwd()]:
            try:
                with open(os.path.join(folder, "probe.txt"), "w", encoding="utf-8") as probe:
                    probe.write("probe")
                written[folder] = "written"
            except OSError as error:
                written[folder] = type(error).__name__
        send({"type": "result", "outputs": {"written": written}})
        return 0
    if mode == "hold":
        # Leaves a file in its own directory and runs until cancelled, so another attempt can try to read it
        # (CA-012.6).
        with open(os.path.join(os.getcwd(), "attempt-file.txt"), "w", encoding="utf-8") as held:
            held.write(str(inputs.get("value", "")))
        send({"type": "log", "level": "info", "message": "holding " + str(inputs.get("value", ""))})
        while not cancelled.wait(0.1):
            send({"type": "heartbeat"})
        return 0
    if mode == "read":
        # Tries to list each folder and read each file it is given (ADR-006, cases 1 and 2).
        seen = {}
        for target in inputs.get("targets", []):
            try:
                if os.path.isdir(target):
                    os.listdir(target)
                else:
                    with open(target, "rb") as read:
                        read.read()
                seen[target] = "read"
            except OSError as error:
                seen[target] = type(error).__name__
        send({"type": "result", "outputs": {"seen": seen}})
        return 0
    if mode == "registry":
        # Tries to create a key and write a value under each "HKLM\\path" or "HKU\\path" it is given (case 9).
        import winreg

        hives = {"HKLM": winreg.HKEY_LOCAL_MACHINE, "HKU": winreg.HKEY_USERS}
        changed = {}
        for target in inputs.get("keys", []):
            hive, path = target.split("\\", 1)
            try:
                with winreg.CreateKeyEx(hives[hive], path, 0, winreg.KEY_WRITE) as key:
                    winreg.SetValueEx(key, "probe", 0, winreg.REG_SZ, "probe")
                changed[target] = "written"
            except OSError as error:
                changed[target] = type(error).__name__
        send({"type": "result", "outputs": {"changed": changed}})
        return 0
    if mode == "pip":
        # Tries to install a local wheel into the interpreter it runs on (case 10; CA-024.3).
        command = [sys.executable, "-m", "pip", "install", "--no-index", "--no-deps", "--no-input", "--disable-pip-version-check", inputs["wheel"]]
        try:
            code = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=float(inputs.get("seconds", 45)), check=False).returncode
            installed = f"exit:{code}"
        except subprocess.TimeoutExpired:
            installed = "timeout"
        send({"type": "result", "outputs": {"installed": installed}})
        return 0
    if mode == "spin":
        # Keeps every processor busy and ignores the cancel, until the attempt's time limit ends it (case 6).
        for _ in range(min(os.cpu_count() or 1, 8)):
            subprocess.Popen([sys.executable, "-I", "-c", "while True: pass"])
        send({"type": "log", "level": "info", "message": "spinning"})
        while True:
            send({"type": "heartbeat"})
            time.sleep(0.1)
    if mode == "result_then_linger":
        send({"type": "result", "outputs": {"done": True}})
        cancelled.wait(30)
        return 0
    return 2


if __name__ == "__main__":
    code = main()
    sys.stdout.flush()
    sys.stderr.flush()
    # Not sys.exit: the stdin thread is still blocked on the pipe, and on Windows the interpreter's shutdown can
    # wait on that read until the agent ends the process (CA-004.4).
    os._exit(code)
