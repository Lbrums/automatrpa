"""Shared helpers for the PoC-04 test steps (disposable, DEC-50).

The launcher writes one JSON start line on stdin (attempt id, work_dir, inputs) and reads stdout;
a line "RESULT <json>" carries the step's report. The full ADR-007 Part 2 protocol (marker, hello)
was validated in PoC-01 and is not repeated here: PoC-04 is about the isolation mechanism.
"""

import ctypes
import json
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
