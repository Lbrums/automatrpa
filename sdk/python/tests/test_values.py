"""The typed value encoding of the step contract (values/v1, Q-ST.1, DEC-89)."""

from __future__ import annotations

from datetime import UTC, datetime, timedelta, timezone
from decimal import Decimal
from zoneinfo import ZoneInfo

import pytest

from automatrpa import values
from automatrpa.values import ContractValueError


@pytest.mark.parametrize(
    ("value", "encoded"),
    [
        ("text", "text"),
        (True, True),
        (None, None),
        (42, 42),
        (2**63 - 1, 2**63 - 1),
        (-(2**63), -(2**63)),
        (Decimal("1000.00"), "1000.00"),
        (Decimal("-0.0"), "0.0"),
        (Decimal("1E+3"), "1000"),
        (datetime(2026, 11, 4, 12, 0, tzinfo=UTC), "2026-11-04T12:00:00+00:00"),
        (datetime(2026, 11, 4, 9, 0, tzinfo=timezone(timedelta(hours=-3))), "2026-11-04T09:00:00-03:00"),
        (
            datetime(2026, 11, 4, 9, 0, 0, 500000, tzinfo=ZoneInfo("America/Sao_Paulo")),
            "2026-11-04T09:00:00.500000-03:00[America/Sao_Paulo]",
        ),
        ([1, "a", [Decimal("2.5")]], [1, "a", ["2.5"]]),
        ((1, 2), [1, 2]),
        ({"a": {"b": Decimal("1")}}, {"a": {"b": "1"}}),
    ],
)
def test_values_encode_as_the_contract_says(value: object, encoded: object) -> None:
    assert values.encode(value) == encoded


@pytest.mark.parametrize(
    ("value", "reason"),
    [
        (2**63, "64-bit"),
        (0.5, "float"),
        (Decimal("NaN"), "finite"),
        (Decimal("Infinity"), "finite"),
        (datetime(2026, 1, 1), "time zone"),  # a naive datetime
        ({1: "a"}, "keys must be text"),
        (b"bytes", "bytes has no contract type"),
        (object(), "object has no contract type"),
        ({"rows": [1, 0.1]}, "out.rows[1]"),
    ],
)
def test_values_without_an_encoding_are_refused_with_their_place(value: object, reason: str) -> None:
    with pytest.raises(ContractValueError, match=reason.replace("[", r"\[").replace("]", r"\]")):
        values.encode(value, "out")


def test_decimals_decode_keeping_their_scale() -> None:
    assert str(values.decimal("1000.00")) == "1000.00"
    for bad in ("01", "1.", "+1", "1e3", " 1", 1):
        with pytest.raises(ContractValueError):
            values.decimal(bad)  # type: ignore[arg-type]


def test_datetimes_decode_to_aware_values_in_their_named_zone() -> None:
    zoned = values.datetime("2026-11-04T09:00:00-03:00[America/Sao_Paulo]")
    assert zoned.tzinfo == ZoneInfo("America/Sao_Paulo")
    assert zoned == datetime(2026, 11, 4, 12, 0, tzinfo=UTC)
    assert values.datetime("2026-11-04T12:00:00Z").utcoffset() == timedelta(0)
    assert values.datetime("2026-11-04T12:00:00.123456789+01:00").microsecond == 123456
    assert values.datetime("2026-11-04T12:00:00.5Z").microsecond == 500000


@pytest.mark.parametrize("bad", ["2026-11-04", "2026-11-04T12:00:00", "2026-11-04T12:00:00Z[Nowhere/Atlantis]", 5])
def test_datetimes_without_an_offset_or_with_an_unknown_zone_are_refused(bad: object) -> None:
    with pytest.raises(ContractValueError):
        values.datetime(bad)  # type: ignore[arg-type]


def test_round_trip_keeps_the_instant_and_the_zone() -> None:
    original = datetime(2026, 3, 8, 1, 30, tzinfo=ZoneInfo("America/New_York"))
    assert values.datetime(str(values.encode(original))) == original
