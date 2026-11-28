"""What the standard SQL steps on external databases share (RF-014, CA-014.3, DEC-40).

Values reach the database only as bound parameters, never written into the statement: a statement names them as
``:name`` and the driver sends them apart from the text. ``pyformat`` rewrites those names for drivers that take
``%(name)s`` (python-tds for SQL Server), leaving quoted text, quoted names and comments as they are. ``cell``
turns what the database answers into values the step contract carries (values/v1). Standard library only: the
drivers come from the homologated catalog (DEC-23, RF-024)."""

from __future__ import annotations

import datetime as _dt
import re
import uuid
from collections.abc import Mapping
from decimal import Decimal

from .step import PermanentError
from .values import encode

PARAMETER_NAME = re.compile(r"^[A-Za-z_][A-Za-z0-9_]{0,63}$")
_IDENTIFIER_CHAR = re.compile(r"[A-Za-z0-9_]")


def parameters(given: object) -> dict[str, object]:
    """The ``parameters`` input checked: an object of names (letters, digits and ``_``) to text, numbers,
    booleans or empty values. A list or an object is refused, since it has no single SQL value."""
    if given is None:
        return {}
    if not isinstance(given, Mapping):
        raise PermanentError("parameters is an object of names and values")
    checked: dict[str, object] = {}
    for name, value in given.items():
        if not isinstance(name, str) or not PARAMETER_NAME.match(name):
            raise PermanentError(f"{name!r} is not a parameter name (letters, digits and _)")
        if value is not None and not isinstance(value, str | int | float | bool):
            raise PermanentError(f"the parameter {name} is text, a number, a boolean or empty")
        checked[name] = value
    return checked


def pyformat(statement: str, names: Mapping[str, object]) -> str:
    """``statement`` with each ``:name`` written ``%(name)s`` and each other ``%`` doubled, for a driver of
    paramstyle ``pyformat``. Text in quotes (``'…'``, ``"…"``, ``[…]``) and comments (``--`` and ``/* */``) is
    kept as it is, ``::`` is not a parameter, and a ``:name`` not in ``names`` is refused."""
    out: list[str] = []
    i, n = 0, len(statement)
    while i < n:
        char = statement[i]
        if char in "'\"[":
            close = "]" if char == "[" else char
            end = i + 1
            while end < n:
                if statement[end] == close:
                    if end + 1 < n and statement[end + 1] == close:
                        end += 2
                        continue
                    break
                end += 1
            if end >= n:
                raise PermanentError("the statement has a quote that does not close")
            out.append(statement[i : end + 1].replace("%", "%%"))
            i = end + 1
        elif statement.startswith("--", i):
            end = statement.find("\n", i)
            end = n if end < 0 else end
            out.append(statement[i:end].replace("%", "%%"))
            i = end
        elif statement.startswith("/*", i):
            end = statement.find("*/", i + 2)
            if end < 0:
                raise PermanentError("the statement has a comment that does not close")
            out.append(statement[i : end + 2].replace("%", "%%"))
            i = end + 2
        elif char == ":" and statement.startswith("::", i):
            out.append("::")
            i += 2
        elif char == ":" and (i == 0 or not _IDENTIFIER_CHAR.match(statement[i - 1])):
            match = re.match(r"[A-Za-z_][A-Za-z0-9_]*", statement[i + 1 :])
            if not match:
                out.append(":")
                i += 1
                continue
            name = match.group(0)
            if name not in names:
                raise PermanentError(f"the statement names :{name}, which is not in parameters")
            out.append(f"%({name})s")
            i += 1 + len(name)
        elif char == "%":
            out.append("%%")
            i += 1
        else:
            out.append(char)
            i += 1
    return "".join(out)


def cell(value: object, column: str) -> object:
    """A value of a row as the contract carries it: decimals and floats as text, date and time types as ISO 8601
    text (with the offset when the database gives one), UUIDs as text. Bytes are refused: a row holds no
    binary value."""
    if value is None or isinstance(value, bool | int | str):
        return encode(value, column)
    if isinstance(value, Decimal):
        return encode(value, column)
    if isinstance(value, float):
        return repr(value)
    if isinstance(value, _dt.datetime | _dt.date | _dt.time):
        return value.isoformat()
    if isinstance(value, uuid.UUID):
        return str(value)
    if isinstance(value, bytes | bytearray | memoryview):
        raise PermanentError(f"the column {column} gives bytes, which a row cannot hold")
    raise PermanentError(f"the column {column} gives a {type(value).__name__}, which a row cannot hold")


def mode(given: object) -> str:
    """``query`` (rows as a table) or ``command`` (rows affected), the two kinds of statement of RF-014."""
    value = "query" if given is None else str(given)
    if value not in ("query", "command"):
        raise PermanentError("mode is query or command")
    return value
