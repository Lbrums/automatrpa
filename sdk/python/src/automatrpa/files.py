"""Paths and text encodings of the standard steps (RF-014, RNF-008).

- ``resolve`` turns a path of an input into a file the step may use: a relative path is inside the attempt
  directory; an absolute one must be inside the attempt directory or one of the folders the environment allows
  (``StepContext.allowed_paths``, CA-014.4). Links are followed before the check, so a link cannot lead out.
  Anything else is a permanent error.
- ``read_text`` and ``write_text`` use the encodings of RNF-008 by name, strictly: a byte the encoding cannot
  read, or a character it cannot write, is a permanent error, never a silent replacement.
"""

from __future__ import annotations

import os
from collections.abc import Iterable
from pathlib import Path

from .step import PermanentError

#: The encodings of RNF-008, by the names the steps take, and Python's codec for each. ``utf-8`` reads a file with
#: or without a byte order mark and writes none; ``utf-8-bom`` writes one.
ENCODINGS: dict[str, str] = {
    "utf-8": "utf-8",
    "utf-8-bom": "utf-8-sig",
    "iso-8859-1": "latin-1",
    "windows-1252": "cp1252",
    "ascii": "ascii",
}


def codec(name: str, *, reading: bool = False) -> str:
    """Python's codec for an encoding name of RNF-008."""
    try:
        found = ENCODINGS[name.lower()]
    except KeyError:
        raise PermanentError(f"the encoding must be one of {', '.join(ENCODINGS)}") from None
    return "utf-8-sig" if reading and found == "utf-8" else found


def _inside(path: str, folder: str) -> bool:
    path, folder = os.path.normcase(path), os.path.normcase(folder)
    try:
        return os.path.commonpath([path, folder]) == folder
    except ValueError:  # another drive, or one relative and one absolute
        return False


def resolve(work_dir: Path, allowed: Iterable[Path], value: str) -> Path:
    """The real path of ``value``, checked against the attempt directory and the allowed folders (CA-014.4)."""
    if not value or "\0" in value:
        raise PermanentError("a file path is required")
    candidate = Path(value)
    if not candidate.is_absolute():
        candidate = work_dir / candidate
    real = os.path.realpath(candidate)
    roots = [os.path.realpath(work_dir), *(os.path.realpath(root) for root in allowed if Path(root).is_absolute())]
    if not any(_inside(real, root) for root in roots):
        raise PermanentError(f"the path {value} is outside the attempt directory and the allowed paths")
    return Path(real)


def is_root(work_dir: Path, allowed: Iterable[Path], path: Path) -> bool:
    """Whether ``path`` is the attempt directory or an allowed folder itself, which a step must not remove."""
    real = os.path.normcase(os.path.realpath(path))
    roots = [work_dir, *(root for root in allowed if Path(root).is_absolute())]
    return any(real == os.path.normcase(os.path.realpath(root)) for root in roots)


def read_text(path: Path, encoding: str = "utf-8") -> str:
    """The text of a file, decoded strictly; line ends are kept as they are."""
    try:
        with path.open("r", encoding=codec(encoding, reading=True), newline="") as source:
            return source.read()
    except UnicodeDecodeError as error:
        raise PermanentError(f"{path.name} is not valid {encoding} text (byte {error.start})") from None
    except FileNotFoundError:
        raise PermanentError(f"{path.name} does not exist") from None


def write_text(path: Path, text: str, encoding: str = "utf-8") -> int:
    """Writes ``text`` encoded strictly, creating the folder; returns the size in bytes."""
    try:
        data = text.encode(codec(encoding))
    except UnicodeEncodeError as error:
        raise PermanentError(f"the text has a character {encoding} cannot write (position {error.start})") from None
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return len(data)
