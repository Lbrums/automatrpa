"""Shared helpers for the PoC-04 steps and for the ADR-006 containment suite (disposable, DEC-50).

The launcher writes one JSON start line on stdin (attempt id, work_dir, inputs) and reads stdout;
a line "RESULT <json>" carries the step's report. The full ADR-007 Part 2 protocol (marker, hello)
was validated in PoC-01 and is not repeated here.
"""

import ctypes
import json
import socket
import sys
from ctypes import wintypes


def start() -> dict:
    return json.loads(sys.stdin.readline())


def result(data: dict) -> None:
    sys.stdout.write("RESULT " + json.dumps(data, separators=(",", ":"), default=str) + "\n")
    sys.stdout.flush()


def attempt(fn):
    """Runs fn and reports {"ok": True, "detail": ...} or {"ok": False, "error": ...}."""
    try:
        return {"ok": True, "detail": str(fn())[:300]}
    except BaseException as e:  # noqa: BLE001 - every failure is a data point here
        return {"ok": False, "error": f"{type(e).__name__}: {e}"[:300]}


def winerror(e: BaseException) -> int | None:
    """Win32 error number behind an OSError/SocketException, when the runtime exposes one."""
    if isinstance(e, OSError) and getattr(e, "winerror", None):
        return int(e.winerror)
    return None


def read_file(path: str, limit: int = 4096) -> dict:
    """Reads a file and reports what was actually read (the dragger decides what it means)."""
    try:
        with open(path, "rb") as f:
            data = f.read(limit)
        text = data.decode("utf-8", "replace")
        return {"ok": True, "bytes": len(data), "content": text[:300]}
    except BaseException as e:  # noqa: BLE001
        return {"ok": False, "error": f"{type(e).__name__}: {e}"[:300], "winerror": winerror(e)}


def write_file(path: str, data: str) -> dict:
    try:
        with open(path, "wb") as f:
            f.write(data.encode("utf-8"))
        return {"ok": True, "bytes": len(data)}
    except BaseException as e:  # noqa: BLE001
        return {"ok": False, "error": f"{type(e).__name__}: {e}"[:300], "winerror": winerror(e)}


def append_file(path: str, data: str) -> dict:
    try:
        with open(path, "ab") as f:
            f.write(data.encode("utf-8"))
        return {"ok": True}
    except BaseException as e:  # noqa: BLE001
        return {"ok": False, "error": f"{type(e).__name__}: {e}"[:300], "winerror": winerror(e)}


def list_dir(path: str) -> dict:
    try:
        return {"ok": True, "entries": sorted(__import__("os").listdir(path))[:20]}
    except BaseException as e:  # noqa: BLE001
        return {"ok": False, "error": f"{type(e).__name__}: {e}"[:300], "winerror": winerror(e)}


def tcp_connect(target: str, timeout: float = 5.0) -> dict:
    """TCP connect to "host:port"; reports the Win32 error number (10013 = WSAEACCES from the firewall)."""
    host, port = target.rsplit(":", 1)
    try:
        s = socket.create_connection((host, int(port)), timeout=timeout)
        s.close()
        return {"ok": True, "error": None, "winerror": 0}
    except BaseException as e:  # noqa: BLE001
        return {"ok": False, "error": f"{type(e).__name__}: {e}"[:300], "winerror": winerror(e)}


_ROOT = {"hklm": 0x80000002, "hkcu": 0x80000001, "hku": 0x80000003}


def reg_write(root: str, key: str, name: str, value: str) -> dict:
    import winreg

    try:
        with winreg.CreateKeyEx(_ROOT[root], key, 0, winreg.KEY_SET_VALUE) as k:
            winreg.SetValueEx(k, name, 0, winreg.REG_SZ, value)
        return {"ok": True, "error": None, "winerror": 0}
    except BaseException as e:  # noqa: BLE001
        return {"ok": False, "error": f"{type(e).__name__}: {e}"[:300], "winerror": winerror(e)}


def reg_read(root: str, key: str, name: str) -> dict:
    import winreg

    try:
        with winreg.OpenKey(_ROOT[root], key, 0, winreg.KEY_READ) as k:
            v, _ = winreg.QueryValueEx(k, name)
        return {"ok": True, "value": str(v)[:200], "error": None, "winerror": 0}
    except BaseException as e:  # noqa: BLE001
        return {"ok": False, "error": f"{type(e).__name__}: {e}"[:300], "winerror": winerror(e)}


def identity() -> dict:
    """User name, integrity level and AppContainer flag of this process's token."""
    adv = ctypes.WinDLL("advapi32", use_last_error=True)
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    size = wintypes.DWORD(256)
    buf = ctypes.create_unicode_buffer(256)
    adv.GetUserNameW(buf, ctypes.byref(size))
    token = wintypes.HANDLE()
    k32.GetCurrentProcess.restype = wintypes.HANDLE
    adv.OpenProcessToken.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.POINTER(wintypes.HANDLE)]
    adv.GetTokenInformation.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD)]
    adv.OpenProcessToken(k32.GetCurrentProcess(), 0x8, ctypes.byref(token))
    is_ac = wintypes.DWORD(0)
    ret = wintypes.DWORD(0)
    adv.GetTokenInformation(token, 29, ctypes.byref(is_ac), 4, ctypes.byref(ret))
    label = ctypes.create_string_buffer(64)
    adv.GetTokenInformation(token, 25, label, 64, ctypes.byref(ret))
    # TOKEN_MANDATORY_LABEL -> SID pointer; the last subauthority is the integrity RID.
    sid = ctypes.cast(label, ctypes.POINTER(ctypes.c_void_p))[0]
    adv.GetSidSubAuthorityCount.restype = ctypes.POINTER(ctypes.c_ubyte)
    adv.GetSidSubAuthority.restype = ctypes.POINTER(wintypes.DWORD)
    count = adv.GetSidSubAuthorityCount(ctypes.c_void_p(sid))[0]
    rid = adv.GetSidSubAuthority(ctypes.c_void_p(sid), count - 1)[0]
    privileges = []
    try:
        import csv
        import subprocess
        out = subprocess.run(["whoami", "/priv", "/fo", "csv", "/nh"], capture_output=True, text=True, timeout=20,
                             creationflags=0x08000000).stdout
        privileges = [row[0] for row in csv.reader(out.splitlines()) if row]
    except Exception as e:  # noqa: BLE001
        privileges = [f"whoami failed: {e}"]
    levels = {0x1000: "low", 0x2000: "medium", 0x2100: "medium_plus", 0x3000: "high", 0x4000: "system"}
    return {"user": buf.value, "integrity": levels.get(rid, hex(rid)), "appcontainer": bool(is_ac.value),
            "privileges": privileges}
