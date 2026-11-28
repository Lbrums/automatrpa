"""Unit tests of the SDK's file and table helpers that the standard steps use (RF-014, CA-014.4, CA-014.5,
RNF-008). The steps themselves are tested as processes in test_std_steps.py."""

from __future__ import annotations

import zipfile
from datetime import UTC, datetime, timedelta, timezone
from decimal import Decimal
from pathlib import Path

import pytest

from automatrpa import files, tabular
from automatrpa.step import PermanentError

# -- files ---------------------------------------------------------------------------------------------------------


def test_the_encodings_of_rnf_008_by_name() -> None:
    assert files.codec("UTF-8") == "utf-8"
    assert files.codec("utf-8", reading=True) == "utf-8-sig"
    assert files.codec("utf-8-bom", reading=True) == "utf-8-sig"
    assert files.codec("windows-1252") == "cp1252"
    with pytest.raises(PermanentError, match="must be one of"):
        files.codec("utf-16")


def test_text_round_trips_strictly_in_every_encoding(tmp_path: Path) -> None:
    for name, text in (
        ("utf-8", "ação €"),
        ("utf-8-bom", "日本"),
        ("iso-8859-1", "ñÿ"),
        ("windows-1252", "€“”"),
        ("ascii", "abc"),
    ):
        path = tmp_path / "sub" / f"{name}.txt"
        size = files.write_text(path, text + "\r\n", name)
        assert size == path.stat().st_size
        assert files.read_text(path, name) == text + "\r\n"
    # A file with a byte order mark reads the same as utf-8 or utf-8-bom.
    assert files.read_text(tmp_path / "sub" / "utf-8-bom.txt", "utf-8") == "日本\r\n"
    with pytest.raises(PermanentError, match="cannot write"):
        files.write_text(tmp_path / "x.txt", "ç", "ascii")
    with pytest.raises(PermanentError, match="not valid utf-8"):
        files.read_text(tmp_path / "sub" / "iso-8859-1.txt", "utf-8")
    with pytest.raises(PermanentError, match="does not exist"):
        files.read_text(tmp_path / "missing.txt")


def test_resolve_keeps_paths_inside_the_attempt_directory_and_the_allowed_folders(tmp_path: Path) -> None:
    work, share = tmp_path / "work", tmp_path / "share"
    work.mkdir()
    share.mkdir()
    assert files.resolve(work, [], "a/b.txt") == Path(work.resolve() / "a" / "b.txt")
    assert files.resolve(work, [share], str(share / "c.txt")) == share.resolve() / "c.txt"
    for value in ("../x", str(tmp_path / "x"), str(share / "c.txt")):
        with pytest.raises(PermanentError, match="outside"):
            files.resolve(work, [], value)
    # A relative allowed path means nothing: allowed folders are absolute.
    with pytest.raises(PermanentError, match="outside"):
        files.resolve(work, [Path("share")], str(share / "c.txt"))
    for value in ("", "a\0b"):
        with pytest.raises(PermanentError, match="required"):
            files.resolve(work, [], value)
    assert files.is_root(work, [share], work)
    assert files.is_root(work, [share], share)
    assert not files.is_root(work, [share], work / "a")


# -- values --------------------------------------------------------------------------------------------------------


def test_values_in_text_form() -> None:
    moment = datetime(2026, 11, 28, 10, 30, tzinfo=UTC)
    assert [tabular.to_text(v) for v in (None, True, False, 3, Decimal("1.50"), moment, "x")] == [
        "",
        "true",
        "false",
        "3",
        "1.50",
        "2026-11-28T10:30:00+00:00",
        "x",
    ]
    with pytest.raises(PermanentError, match="time zone"):
        tabular.to_text(datetime(2026, 1, 1))
    assert tabular.from_text("", "int") is None
    assert tabular.from_text("x", "string") == "x"
    assert tabular.from_text("-4", "int") == -4
    assert tabular.from_text("1.50", "decimal") == Decimal("1.50")
    assert tabular.from_text("TRUE", "bool") is True
    assert tabular.from_text("2026-11-28T10:30:00-03:00", "datetime") == moment + timedelta(hours=3)
    for text, kind in (("x", "int"), ("x", "decimal"), ("yes", "bool"), ("2026-11-28T10:30:00", "datetime")):
        with pytest.raises(PermanentError, match="is not a"):
            tabular.from_text(text, kind)
    with pytest.raises(PermanentError, match="column type"):
        tabular.from_text("x", "float")


# -- CSV -----------------------------------------------------------------------------------------------------------


def test_csv_round_trip_with_types_quotes_and_line_breaks(tmp_path: Path) -> None:
    path = tmp_path / "out" / "t.csv"
    rows: list[list[tabular.Cell]] = [["a;b", 1, Decimal("2.50"), True], ['x "y"\nz', None, None, False]]
    assert tabular.write_csv(path, ["s", "i", "d", "b"], rows, delimiter=";", encoding="windows-1252") == 2
    assert path.read_bytes().count(b"\r\n") == 3  # CRLF ends the lines; a line break inside a cell stays as it is
    columns, back = tabular.read_csv(
        path, delimiter=";", encoding="windows-1252", types={"i": "int", "d": "decimal", "b": "bool"}
    )
    assert columns == ["s", "i", "d", "b"]
    assert back == [["a;b", 1, Decimal("2.50"), True], ['x "y"\nz', None, None, False]]
    no_header = tmp_path / "n.csv"
    tabular.write_csv(no_header, ["a", "b"], [["1", "2"]], header=False)
    assert tabular.read_csv(no_header, header=False) == (["column_1", "column_2"], [["1", "2"]])
    short = tmp_path / "short.csv"
    short.write_text("a,b,c\n1\n", encoding="utf-8")
    assert tabular.read_csv(short)[1] == [["1", "", ""]]
    empty = tmp_path / "empty.csv"
    empty.write_text("", encoding="utf-8")
    assert tabular.read_csv(empty) == ([], [])


def test_csv_errors_are_permanent(tmp_path: Path) -> None:
    path = tmp_path / "t.csv"
    with pytest.raises(PermanentError, match="one character"):
        tabular.write_csv(path, ["a"], [], delimiter=";;")
    with pytest.raises(PermanentError, match="one character"):
        tabular.read_csv(path, quote="")
    with pytest.raises(PermanentError, match="cells, not"):
        tabular.write_csv(path, ["a"], [["1", "2"]])
    with pytest.raises(PermanentError, match="cannot write"):
        tabular.write_csv(path, ["a"], [["ç"]], encoding="ascii")
    with pytest.raises(PermanentError, match="does not exist"):
        tabular.read_csv(tmp_path / "missing.csv")
    path.write_bytes(b"a\n\xe7\n")
    with pytest.raises(PermanentError, match="not valid utf-8"):
        tabular.read_csv(path)
    path.write_text('a\n"x"y\n', encoding="utf-8")
    with pytest.raises(PermanentError, match="not valid CSV"):
        tabular.read_csv(path)
    path.write_text("a\n1,2\n", encoding="utf-8")
    with pytest.raises(PermanentError, match="more cells"):
        tabular.read_csv(path)


# -- XLSX ----------------------------------------------------------------------------------------------------------


def test_xlsx_round_trip_keeps_every_type(tmp_path: Path) -> None:
    path = tmp_path / "w.xlsx"
    moment = datetime(2026, 11, 28, 10, 30, 15, 123000, tzinfo=timezone(timedelta(hours=-3)))
    rows: list[list[tabular.Cell]] = [
        ["text", "  spaced ", 42, -1, Decimal("10.10"), Decimal("3"), True, False, moment, None, "a\x01b <&>"],
    ]
    assert tabular.write_xlsx(path, {"Um": rows, "Dois": [["x"]]}) == 2
    back = tabular.read_xlsx(path, "Um")
    assert back == [
        [
            "text",
            "  spaced ",
            42,
            -1,
            Decimal("10.10"),
            Decimal("3.0"),
            True,
            False,
            moment.astimezone(UTC),
            None,
            "ab <&>",
        ]
    ]
    assert tabular.read_xlsx(path, 2) == [["x"]]
    assert tabular.read_xlsx(path, 1, "B1:C1") == [["  spaced ", 42]]
    assert tabular.read_xlsx(path, 1, "A5:B6") == []
    refused: list[tuple[str, dict[str, list[list[tabular.Cell]]]]] = [("e", {"": []}), ("b", {"a/b": []}), ("n", {})]
    for name, sheets in refused:
        with pytest.raises(PermanentError):
            tabular.write_xlsx(tmp_path / f"{name}.xlsx", sheets)
    with pytest.raises(PermanentError, match="finite"):
        tabular.write_xlsx(tmp_path / "nan.xlsx", {"s": [[Decimal("NaN")]]})
    with pytest.raises(PermanentError, match="time zone"):
        tabular.write_xlsx(tmp_path / "naive.xlsx", {"s": [[datetime(2026, 1, 1)]]})
    assert tabular.column_name(0) == "A"
    assert tabular.column_name(27) == "AB"
    assert tabular.column_index("AB") == 27


def excel_like(path: Path, sheet_xml: str, styles: str = "", shared: str = "") -> Path:
    """A workbook laid out as Excel writes one: shared strings, styles, an absolute relationship target."""
    main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
    rels = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
    with zipfile.ZipFile(path, "w") as archive:
        archive.writestr(
            "xl/workbook.xml",
            f'<workbook xmlns="{main}" xmlns:r="{rels}"><sheets><sheet name="Plan1" sheetId="1" r:id="rId1"/>'
            "</sheets></workbook>",
        )
        archive.writestr(
            "xl/_rels/workbook.xml.rels",
            '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
            f'<Relationship Id="rId1" Type="{rels}/worksheet" Target="/xl/worksheets/sheet1.xml"/></Relationships>',
        )
        archive.writestr(
            "xl/worksheets/sheet1.xml", f'<worksheet xmlns="{main}"><sheetData>{sheet_xml}</sheetData></worksheet>'
        )
        if styles:
            archive.writestr("xl/styles.xml", f'<styleSheet xmlns="{main}">{styles}</styleSheet>')
        if shared:
            archive.writestr("xl/sharedStrings.xml", f'<sst xmlns="{main}">{shared}</sst>')
    return path


def test_xlsx_as_excel_writes_it(tmp_path: Path) -> None:
    path = excel_like(
        tmp_path / "e.xlsx",
        '<row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c><c r="C1" t="str"><v>f</v></c></row>'
        '<row r="2"><c r="A2" s="1"><v>46354.4375</v></c><c r="B2"><v>1.5</v></c><c r="C2" t="e"><v>#N/A</v></c>'
        '<c r="D2"/></row>',
        styles='<numFmts count="1"><numFmt numFmtId="164" formatCode="dd/mm/yyyy\\ hh:mm"/></numFmts>'
        '<cellXfs count="2"><xf numFmtId="0"/><xf numFmtId="164"/></cellXfs>',
        shared="<si><t>Nome</t></si><si><r><t>Va</t></r><r><t>lor</t></r></si>",
    )
    assert tabular.read_xlsx(path) == [
        ["Nome", "Valor", "f", None],
        [datetime(2026, 11, 28, 10, 30, tzinfo=UTC), Decimal("1.5"), "#N/A", None],
    ]


def test_xlsx_errors_are_permanent(tmp_path: Path) -> None:
    good = tmp_path / "g.xlsx"
    tabular.write_xlsx(good, {"s": [["a"]]})
    cases = {
        "missing": tmp_path / "missing.xlsx",
        "encrypted": tmp_path / "enc.xlsx",
        "parts": tmp_path / "parts.xlsx",
        "xml": excel_like(tmp_path / "xml.xlsx", "<row"),
        "reference": excel_like(tmp_path / "ref.xlsx", '<row r="1"><c><v>1</v></c></row>'),
        "shared": excel_like(tmp_path / "sh.xlsx", '<row r="1"><c r="A1" t="s"><v>3</v></c></row>'),
        "number": excel_like(tmp_path / "num.xlsx", '<row r="1"><c r="A1"><v>abc</v></c></row>'),
    }
    cases["encrypted"].write_bytes(b"\xd0\xcf\x11\xe0 fake")
    with zipfile.ZipFile(cases["parts"], "w") as archive:
        archive.writestr("x.txt", "fake")
    for name, path in cases.items():
        with pytest.raises(PermanentError):
            tabular.read_xlsx(path)
        assert name
    for sheet, cell_range in ((2, None), ("none", None), (1, "A1"), (1, "B2:A1"), (1, "A1:ZZZZ1")):
        with pytest.raises(PermanentError):
            tabular.read_xlsx(good, sheet, cell_range)
    with zipfile.ZipFile(tmp_path / "nosheet.xlsx", "w") as archive, zipfile.ZipFile(good) as source:
        for item in source.infolist():
            if "worksheets" not in item.filename:
                archive.writestr(item, source.read(item))
    with pytest.raises(PermanentError, match="no content"):
        tabular.read_xlsx(tmp_path / "nosheet.xlsx")


def test_a_workbook_part_that_expands_too_far_is_refused(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    path = tmp_path / "big.xlsx"
    tabular.write_xlsx(path, {"s": [["x" * 1000]]})
    monkeypatch.setattr(tabular, "MAX_PART_BYTES", 100)
    with pytest.raises(PermanentError, match="larger than"):
        tabular.read_xlsx(path)


def test_table_rows_by_column_name() -> None:
    assert tabular.table_rows(["a", "b"], [[1, "x"], [2]]) == [{"a": 1, "b": "x"}, {"a": 2}]
