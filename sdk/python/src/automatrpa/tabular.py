"""CSV and XLSX for the standard steps (RF-014, CA-014.5, RNF-008), with the standard library only.

Values are the contract's scalars: ``str``, ``int``, ``Decimal``, ``bool``, aware ``datetime`` and ``None`` (an
empty cell). CSV holds text: ``read_csv`` gives text unless a column is given a type, and ``write_csv`` writes
each value in the contract's text form (decimal as written, datetime in RFC 3339, bool as ``true``/``false``).
XLSX keeps the types: numbers, booleans, text and dates (written in UTC, read back as UTC). A decimal is written
with its digits, so it reads back equal; a whole decimal gets ``.0`` so it stays a decimal.

Password-protected workbooks are encrypted containers, not ZIP files: they are refused as permanent errors.
"""

from __future__ import annotations

import csv
import io
import re
import zipfile
from collections.abc import Iterable, Mapping, Sequence
from datetime import UTC, datetime, timedelta
from decimal import Decimal, InvalidOperation
from pathlib import Path
from typing import Any
from xml.etree import ElementTree
from xml.sax.saxutils import escape

from .files import codec
from .step import PermanentError

Cell = str | int | Decimal | bool | datetime | None

#: The most a workbook part may expand to, against archives that expand without end.
MAX_PART_BYTES = 256 * 1024 * 1024
#: The most rows a read returns.
MAX_ROWS = 1_000_000

_EPOCH = datetime(1899, 12, 30, tzinfo=UTC)
_MAIN = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
_RELS = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
_PACKAGE_RELS = "http://schemas.openxmlformats.org/package/2006/relationships"
_NS = {"m": _MAIN}
_DATE_FORMATS = {14, 15, 16, 17, 18, 19, 20, 21, 22, 45, 46, 47}
_CELL = re.compile(r"^([A-Z]{1,3})([1-9][0-9]{0,6})$")
_INVALID_XML = re.compile("[\x00-\x08\x0b\x0c\x0e-\x1f]")


# -- values ------------------------------------------------------------------------------------------------------


def to_text(value: Cell) -> str:
    """The contract's text form of a value."""
    if value is None:
        return ""
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, datetime):
        if value.tzinfo is None:
            raise PermanentError("a datetime needs a time zone")
        return value.isoformat()
    return str(value)


def from_text(text: str, kind: str) -> Cell:
    """A text cell as a value of ``kind``: string, int, decimal, bool or datetime; empty is ``None``."""
    if text == "":
        return None
    try:
        if kind == "string":
            return text
        if kind == "int":
            return int(text)
        if kind == "decimal":
            return Decimal(text)
        if kind == "bool":
            if text.lower() in ("true", "false"):
                return text.lower() == "true"
            raise ValueError(text)
        if kind == "datetime":
            parsed = datetime.fromisoformat(text)
            if parsed.tzinfo is None:
                raise ValueError(text)
            return parsed
    except (ValueError, InvalidOperation):
        raise PermanentError(f"{text!r} is not a {kind}") from None
    raise PermanentError(f"the column type must be string, int, decimal, bool or datetime, not {kind}")


# -- CSV ---------------------------------------------------------------------------------------------------------


def read_csv(
    path: Path,
    *,
    encoding: str = "utf-8",
    delimiter: str = ",",
    quote: str = '"',
    header: bool = True,
    types: Mapping[str, str] | None = None,
) -> tuple[list[str], list[list[Cell]]]:
    """The columns and rows of a CSV file. Without a header the columns are ``column_1``, ``column_2``..."""
    if len(delimiter) != 1 or len(quote) != 1:
        raise PermanentError("the delimiter and the quote are one character each")
    try:
        with path.open("r", encoding=codec(encoding, reading=True), newline="") as source:
            lines = list(csv.reader(source, delimiter=delimiter, quotechar=quote, strict=True))
    except UnicodeDecodeError as error:
        raise PermanentError(f"{path.name} is not valid {encoding} text (byte {error.start})") from None
    except csv.Error as error:
        raise PermanentError(f"{path.name} is not valid CSV: {error}") from None
    except FileNotFoundError:
        raise PermanentError(f"{path.name} does not exist") from None
    if not lines:
        return [], []
    width = max(len(line) for line in lines)
    columns = lines[0] if header else [f"column_{i + 1}" for i in range(width)]
    body = lines[1:] if header else lines
    if len(body) > MAX_ROWS:
        raise PermanentError(f"the file has more than {MAX_ROWS} rows")
    kinds = [(types or {}).get(name, "string") for name in columns]
    rows: list[list[Cell]] = []
    for number, line in enumerate(body, start=2 if header else 1):
        if len(line) > len(columns):
            raise PermanentError(f"line {number} has more cells than the header")
        padded = [*line, *([""] * (len(columns) - len(line)))]
        rows.append(
            [from_text(cell, kind) if kind != "string" else cell for cell, kind in zip(padded, kinds, strict=True)]
        )
    return columns, rows


def write_csv(
    path: Path,
    columns: Sequence[str],
    rows: Iterable[Sequence[Cell]],
    *,
    encoding: str = "utf-8",
    delimiter: str = ",",
    quote: str = '"',
    header: bool = True,
) -> int:
    """Writes a CSV file with CRLF line ends; returns the number of rows."""
    if len(delimiter) != 1 or len(quote) != 1:
        raise PermanentError("the delimiter and the quote are one character each")
    buffer = io.StringIO(newline="")
    writer = csv.writer(buffer, delimiter=delimiter, quotechar=quote, lineterminator="\r\n")
    if header:
        writer.writerow(columns)
    count = 0
    for row in rows:
        if len(row) != len(columns):
            raise PermanentError(f"row {count + 1} has {len(row)} cells, not {len(columns)}")
        writer.writerow([to_text(value) for value in row])
        count += 1
    try:
        data = buffer.getvalue().encode(codec(encoding))
    except UnicodeEncodeError as error:
        raise PermanentError(f"a cell has a character {encoding} cannot write (position {error.start})") from None
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return count


# -- XLSX --------------------------------------------------------------------------------------------------------


def column_name(index: int) -> str:
    """``0`` is ``A``, ``26`` is ``AA``."""
    name = ""
    index += 1
    while index:
        index, rest = divmod(index - 1, 26)
        name = chr(65 + rest) + name
    return name


def column_index(name: str) -> int:
    """``A`` is ``0``."""
    index = 0
    for letter in name:
        index = index * 26 + ord(letter) - 64
    return index - 1


def _cell_xml(reference: str, value: Cell) -> str:
    if value is None:
        return ""
    if isinstance(value, bool):
        return f'<c r="{reference}" t="b"><v>{int(value)}</v></c>'
    if isinstance(value, int):
        return f'<c r="{reference}"><v>{value}</v></c>'
    if isinstance(value, Decimal):
        if not value.is_finite():
            raise PermanentError("a decimal cell must be a finite number")
        text = format(value, "f")
        return f'<c r="{reference}"><v>{text if "." in text else text + ".0"}</v></c>'
    if isinstance(value, datetime):
        if value.tzinfo is None:
            raise PermanentError("a datetime needs a time zone")
        serial = (value.astimezone(UTC) - _EPOCH) / timedelta(days=1)
        return f'<c r="{reference}" s="1"><v>{serial!r}</v></c>'
    text = _INVALID_XML.sub("", str(value))
    space = ' xml:space="preserve"' if text != text.strip() else ""
    return f'<c r="{reference}" t="inlineStr"><is><t{space}>{escape(text)}</t></is></c>'


def write_xlsx(path: Path, sheets: Mapping[str, Iterable[Sequence[Cell]]]) -> int:
    """Writes a workbook with one sheet per entry, in order; returns the number of rows written."""
    if not sheets:
        raise PermanentError("a workbook has at least one sheet")
    names = list(sheets)
    for name in names:
        if not 1 <= len(name) <= 31 or any(c in name for c in "[]:*?/\\"):
            raise PermanentError(f"{name!r} is not a sheet name Excel accepts")
    path.parent.mkdir(parents=True, exist_ok=True)
    total = 0
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as archive:
        overrides = "".join(
            f'<Override PartName="/xl/worksheets/sheet{i}.xml" '
            'ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>'
            for i in range(1, len(names) + 1)
        )
        archive.writestr(
            "[Content_Types].xml",
            '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
            '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
            '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
            '<Default Extension="xml" ContentType="application/xml"/>'
            '<Override PartName="/xl/workbook.xml" '
            'ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>'
            '<Override PartName="/xl/styles.xml" '
            'ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>'
            f"{overrides}</Types>",
        )
        archive.writestr(
            "_rels/.rels",
            f'<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="{_PACKAGE_RELS}">'
            f'<Relationship Id="rId1" Type="{_RELS}/officeDocument" Target="xl/workbook.xml"/></Relationships>',
        )
        sheet_list = "".join(
            f'<sheet name="{escape(name, {chr(34): "&quot;"})}" sheetId="{i}" r:id="rId{i}"/>'
            for i, name in enumerate(names, start=1)
        )
        archive.writestr(
            "xl/workbook.xml",
            f'<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="{_MAIN}" xmlns:r="{_RELS}">'
            f"<sheets>{sheet_list}</sheets></workbook>",
        )
        relations = "".join(
            f'<Relationship Id="rId{i}" Type="{_RELS}/worksheet" Target="worksheets/sheet{i}.xml"/>'
            for i in range(1, len(names) + 1)
        )
        styles_id = len(names) + 1
        archive.writestr(
            "xl/_rels/workbook.xml.rels",
            f'<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="{_PACKAGE_RELS}">'
            f'{relations}<Relationship Id="rId{styles_id}" Type="{_RELS}/styles" Target="styles.xml"/></Relationships>',
        )
        archive.writestr(
            "xl/styles.xml",
            f'<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="{_MAIN}">'
            '<fonts count="1"><font><sz val="11"/><name val="Calibri"/></font></fonts>'
            '<fills count="1"><fill><patternFill patternType="none"/></fill></fills>'
            '<borders count="1"><border/></borders>'
            '<cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>'
            '<cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>'
            '<xf numFmtId="22" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs>'
            "</styleSheet>",
        )
        for i, name in enumerate(names, start=1):
            body = io.StringIO()
            for number, row in enumerate(sheets[name], start=1):
                cells = "".join(_cell_xml(f"{column_name(c)}{number}", value) for c, value in enumerate(row))
                body.write(f'<row r="{number}">{cells}</row>')
                total += 1
            archive.writestr(
                f"xl/worksheets/sheet{i}.xml",
                f'<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="{_MAIN}">'
                f"<sheetData>{body.getvalue()}</sheetData></worksheet>",
            )
    return total


def _part(archive: zipfile.ZipFile, name: str) -> ElementTree.Element | None:
    try:
        info = archive.getinfo(name)
    except KeyError:
        return None
    if info.file_size > MAX_PART_BYTES:
        raise PermanentError(f"the workbook part {name} is larger than {MAX_PART_BYTES} bytes")
    try:
        return ElementTree.fromstring(archive.read(info))  # noqa: S314 - no external entities are resolved
    except ElementTree.ParseError as error:
        raise PermanentError(f"the workbook part {name} is not valid XML: {error}") from None


def _date_styles(styles: ElementTree.Element | None) -> set[int]:
    if styles is None:
        return set()
    custom: set[int] = set()
    for item in styles.findall("m:numFmts/m:numFmt", _NS):
        code = re.sub(r'"[^"]*"|\[[^\]]*\]|\\.', "", item.get("formatCode", "")).lower()
        if re.search(r"[dmyhs]", code):
            custom.add(int(item.get("numFmtId", "0")))
    dates = _DATE_FORMATS | custom
    xfs = styles.findall("m:cellXfs/m:xf", _NS)
    return {i for i, xf in enumerate(xfs) if int(xf.get("numFmtId", "0")) in dates}


def _number(text: str, date: bool) -> Cell:
    if date:
        moment = _EPOCH + timedelta(days=float(text))
        return moment.replace(microsecond=round(moment.microsecond / 1000) * 1000 % 1_000_000)
    if re.fullmatch(r"-?[0-9]+", text):
        return int(text)
    try:
        return Decimal(text)
    except InvalidOperation:
        raise PermanentError(f"{text!r} is not a number") from None


def read_xlsx(path: Path, sheet: str | int = 1, cell_range: str | None = None) -> list[list[Cell]]:
    """The rows of a sheet, by name or by position from 1, optionally limited to a range such as ``A1:D20``."""
    try:
        archive = zipfile.ZipFile(path)
    except FileNotFoundError:
        raise PermanentError(f"{path.name} does not exist") from None
    except zipfile.BadZipFile:
        raise PermanentError(
            f"{path.name} is not an XLSX workbook; password-protected workbooks are not supported in this version"
        ) from None
    with archive:
        workbook = _part(archive, "xl/workbook.xml")
        relations = _part(archive, "xl/_rels/workbook.xml.rels")
        if workbook is None or relations is None:
            raise PermanentError(f"{path.name} is not an XLSX workbook")
        sheets = workbook.findall("m:sheets/m:sheet", _NS)
        if isinstance(sheet, int):
            if not 1 <= sheet <= len(sheets):
                raise PermanentError(f"the workbook has {len(sheets)} sheets, not {sheet}")
            chosen = sheets[sheet - 1]
        else:
            matches = [s for s in sheets if s.get("name") == sheet]
            if not matches:
                raise PermanentError(f"the workbook has no sheet {sheet!r}")
            chosen = matches[0]
        target_id = chosen.get(f"{{{_RELS}}}id")
        targets = {r.get("Id"): r.get("Target", "") for r in relations}
        target = targets.get(target_id, "").lstrip("/")
        part = _part(archive, target if target.startswith("xl/") else "xl/" + target)
        if part is None:
            raise PermanentError(f"the sheet {chosen.get('name')!r} has no content")
        shared_part = _part(archive, "xl/sharedStrings.xml")
        shared = (
            ["".join(t.text or "" for t in item.iter(f"{{{_MAIN}}}t")) for item in shared_part.findall("m:si", _NS)]
            if shared_part is not None
            else []
        )
        dates = _date_styles(_part(archive, "xl/styles.xml"))
        bounds = _bounds(cell_range)
        grid: dict[int, dict[int, Cell]] = {}
        for row in part.iterfind("m:sheetData/m:row", _NS):
            for cell in row.iterfind("m:c", _NS):
                match = _CELL.match(cell.get("r", ""))
                if match is None:
                    raise PermanentError("a cell of the sheet has no reference")
                column, number = column_index(match.group(1)), int(match.group(2))
                if bounds and not (bounds[0] <= column <= bounds[2] and bounds[1] <= number <= bounds[3]):
                    continue
                grid.setdefault(number, {})[column] = _value(cell, shared, dates)
                if len(grid) > MAX_ROWS:
                    raise PermanentError(f"the sheet has more than {MAX_ROWS} rows")
        if not grid:
            return []
        first_row = bounds[1] if bounds else min(grid)
        last_row = bounds[3] if bounds else max(grid)
        first_column = bounds[0] if bounds else 0
        last_column = bounds[2] if bounds else max(max(cells) for cells in grid.values())
        last_row = min(last_row, max(grid))
        return [
            [grid.get(r, {}).get(c) for c in range(first_column, last_column + 1)]
            for r in range(first_row, last_row + 1)
        ]


def _bounds(cell_range: str | None) -> tuple[int, int, int, int] | None:
    if not cell_range:
        return None
    parts = cell_range.upper().split(":")
    matches = [_CELL.match(p) for p in parts]
    if len(parts) != 2 or None in matches:
        raise PermanentError(f"{cell_range!r} is not a range such as A1:D20")
    (a, b) = (m for m in matches if m is not None)
    left, top, right, bottom = column_index(a.group(1)), int(a.group(2)), column_index(b.group(1)), int(b.group(2))
    if left > right or top > bottom:
        raise PermanentError(f"{cell_range!r} is not a range from the top left to the bottom right")
    return left, top, right, bottom


def _value(cell: ElementTree.Element, shared: list[str], dates: set[int]) -> Cell:
    kind = cell.get("t", "n")
    raw = cell.find("m:v", _NS)
    text = raw.text if raw is not None and raw.text is not None else ""
    if kind == "inlineStr":
        return "".join(t.text or "" for t in cell.iter(f"{{{_MAIN}}}t"))
    if kind == "s":
        index = int(text)
        if not 0 <= index < len(shared):
            raise PermanentError("a cell names a shared text the workbook does not have")
        return shared[index]
    if kind in ("str", "e"):
        return text
    if kind == "b":
        return text == "1"
    if text == "":
        return None
    return _number(text, int(cell.get("s", "0")) in dates)


def table_rows(columns: Sequence[str], rows: Iterable[Sequence[Cell]]) -> list[dict[str, Any]]:
    """Rows as objects by column name, the shape of the steps' ``list<object>`` outputs."""
    return [dict(zip(columns, row, strict=False)) for row in rows]
