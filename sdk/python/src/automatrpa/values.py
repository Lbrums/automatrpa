"""Typed values of the step contract (values/v1, DEC-89, docs/architecture/step-contract.md section 2).

Outputs are encoded from Python values: ``Decimal`` as text keeping its scale, aware ``datetime`` as RFC 3339
(with the IANA zone in brackets when it is a ``ZoneInfo``), ``int`` within 64 bits, ``bool``, ``str``, lists and
string-keyed mappings. A ``float`` has no contract type: use ``Decimal``. Inputs arrive encoded; ``decimal`` and
``datetime`` turn them back into Python values.
"""

from __future__ import annotations

import re
from collections.abc import Mapping, Sequence
from datetime import datetime as _datetime
from decimal import Decimal, InvalidOperation
from zoneinfo import ZoneInfo

__all__ = ["IDENTIFIER", "RELATIVE_PATH", "ContractValueError", "datetime", "decimal", "encode"]

INT64_MIN = -(2**63)
INT64_MAX = 2**63 - 1

IDENTIFIER = re.compile(r"[a-z][a-z0-9_]{0,63}")
RELATIVE_PATH = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9_.-]*(?:/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*")
_DECIMAL = re.compile(r"-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?")
_DATETIME = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,9})?)(Z|[+-][0-9]{2}:[0-9]{2})"
    r"(?:\[([A-Za-z0-9_+-]+(?:/[A-Za-z0-9_+-]+)*)\])?"
)


class ContractValueError(ValueError):
    """A value that has no encoding in the step contract."""


def encode(value: object, where: str = "value") -> object:
    """The JSON form of ``value`` in the values/v1 encoding. Raises ``ContractValueError`` naming ``where``."""
    if value is None or isinstance(value, (str, bool)):
        return value
    if isinstance(value, int):
        if not INT64_MIN <= value <= INT64_MAX:
            raise ContractValueError(f"{where}: {value} does not fit in a 64-bit int")
        return value
    if isinstance(value, float):
        raise ContractValueError(f"{where}: a float has no contract type; use decimal.Decimal")
    if isinstance(value, Decimal):
        return _encode_decimal(value, where)
    if isinstance(value, _datetime):
        return _encode_datetime(value, where)
    if isinstance(value, Mapping):
        encoded: dict[str, object] = {}
        for key, item in value.items():
            if not isinstance(key, str):
                raise ContractValueError(f"{where}: object keys must be text, not {type(key).__name__}")
            encoded[key] = encode(item, f"{where}.{key}")
        return encoded
    if isinstance(value, Sequence) and not isinstance(value, (bytes, bytearray)):
        return [encode(item, f"{where}[{i}]") for i, item in enumerate(value)]
    raise ContractValueError(f"{where}: {type(value).__name__} has no contract type")


def _encode_decimal(value: Decimal, where: str) -> str:
    if not value.is_finite():
        raise ContractValueError(f"{where}: {value} is not a finite decimal")
    text = format(value, "f")
    if text.startswith("-") and not value:
        text = text[1:]  # -0 has no form in the contract
    return text


def _encode_datetime(value: _datetime, where: str) -> str:
    if value.tzinfo is None or value.utcoffset() is None:
        raise ContractValueError(f"{where}: a datetime needs a time zone or an offset (RNF-007)")
    text = value.isoformat()
    if isinstance(value.tzinfo, ZoneInfo):
        text += f"[{value.tzinfo.key}]"
    return text


def decimal(text: str) -> Decimal:
    """A decimal input or output back as ``Decimal``, keeping its scale."""
    if not isinstance(text, str) or _DECIMAL.fullmatch(text) is None:
        raise ContractValueError(f"{text!r} is not a decimal of the contract")
    try:
        return Decimal(text)
    except InvalidOperation as error:  # pragma: no cover - the pattern already guarantees a valid literal
        raise ContractValueError(f"{text!r} is not a decimal of the contract") from error


def datetime(text: str) -> _datetime:
    """A datetime input back as an aware ``datetime``; with the zone in brackets, in that ``ZoneInfo``."""
    match = _DATETIME.fullmatch(text) if isinstance(text, str) else None
    if match is None:
        raise ContractValueError(f"{text!r} is not a datetime of the contract")
    stamp, offset, zone = match.groups()
    if "." in stamp:
        whole, fraction = stamp.split(".")
        stamp = f"{whole}.{fraction[:6].ljust(6, '0')}"  # Python keeps microseconds
    parsed = _datetime.fromisoformat(stamp + ("+00:00" if offset == "Z" else offset))
    if zone is None:
        return parsed
    try:
        named = ZoneInfo(zone)
    except (KeyError, ValueError) as error:
        raise ContractValueError(f"{text!r} names an unknown time zone") from error
    return parsed.astimezone(named)
