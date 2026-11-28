"""The SQL helpers of the standard SQL steps (RF-014, CA-014.3): parameters checked, ``:name`` rewritten for a
pyformat driver without touching quoted text or comments, and database values in the contract encoding."""

from __future__ import annotations

import datetime as dt
import uuid
from decimal import Decimal

import pytest

from automatrpa.sql import cell, mode, parameters, pyformat
from automatrpa.step import PermanentError


def test_ca_014_3_pyformat_binds_names_and_leaves_quotes_and_comments_alone() -> None:
    names = {"name": 1, "day": 2}
    assert pyformat("SELECT * FROM t WHERE a = :name AND b = :day", names) == (
        "SELECT * FROM t WHERE a = %(name)s AND b = %(day)s"
    )
    # A :name inside quotes, brackets or comments is text; a literal % is doubled everywhere.
    statement = "SELECT ':name', \"x:name\", [y:name], 5 % 2 -- :name 10%\n/* :day % */ FROM t WHERE c = :day"
    assert pyformat(statement, names) == (
        "SELECT ':name', \"x:name\", [y:name], 5 %% 2 -- :name 10%%\n/* :day %% */ FROM t WHERE c = %(day)s"
    )
    # Doubled quotes stay inside the text; casts and labels are not parameters.
    assert pyformat("SELECT 'it''s :name', x::int, a.b:c, :", {}) == "SELECT 'it''s :name', x::int, a.b:c, :"
    with pytest.raises(PermanentError, match=":absent"):
        pyformat("SELECT :absent", names)
    with pytest.raises(PermanentError, match="quote"):
        pyformat("SELECT 'open", names)
    with pytest.raises(PermanentError, match="comment"):
        pyformat("SELECT 1 /* open", names)
    assert pyformat("SELECT 1 -- to the end", {}) == "SELECT 1 -- to the end"


def test_parameters_are_names_to_single_values() -> None:
    assert parameters(None) == {}
    assert parameters({"a": "x", "b": 1, "c": None, "d": True, "e": 1.5}) == {
        "a": "x",
        "b": 1,
        "c": None,
        "d": True,
        "e": 1.5,
    }
    for refused in ([1], {"bad name": 1}, {"1a": 1}, {"v": [1]}, {"v": {"x": 1}}, {"x" * 65: 1}):
        with pytest.raises(PermanentError):
            parameters(refused)


def test_cells_are_carried_in_the_contract_encoding() -> None:
    zone = dt.timezone(dt.timedelta(hours=-3))
    assert cell(None, "c") is None
    assert cell(True, "c") is True
    assert cell(7, "c") == 7
    assert cell("x", "c") == "x"
    assert cell(Decimal("10.50"), "c") == "10.50"
    assert cell(0.25, "c") == "0.25"
    assert cell(dt.date(2026, 1, 2), "c") == "2026-01-02"
    assert cell(dt.datetime(2026, 1, 2, 3, 4, 5, tzinfo=zone), "c") == "2026-01-02T03:04:05-03:00"
    assert cell(dt.datetime(2026, 1, 2, 3, 4, 5), "c") == "2026-01-02T03:04:05"
    assert cell(dt.time(8, 30), "c") == "08:30:00"
    fixed = uuid.UUID("12345678-1234-5678-1234-567812345678")
    assert cell(fixed, "c") == str(fixed)
    with pytest.raises(PermanentError, match="bytes"):
        cell(b"\x00", "blob")
    with pytest.raises(PermanentError, match="list"):
        cell([1], "arr")


def test_mode_is_query_or_command() -> None:
    assert mode(None) == "query"
    assert mode("command") == "command"
    with pytest.raises(PermanentError):
        mode("script")
