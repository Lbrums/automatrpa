"""std.files.operation: file operations of the standard library (RF-014, CA-014.4, RNF-008)."""

from __future__ import annotations

import fnmatch
import hashlib
import shutil
import sys
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.files import is_root, read_text, resolve, write_text
from automatrpa.step import PermanentError, StepContext, TransientError, main

MAX_LIST = 10_000
MAX_EXPANDED = 4 * 1024 * 1024 * 1024
OPERATIONS = ("copy", "move", "delete", "list", "zip", "unzip", "read_text", "write_text", "hash")


def files_under(folder: Path, pattern: str, recursive: bool) -> list[Path]:
    found = sorted(
        p
        for p in (folder.rglob("*") if recursive else folder.iterdir())
        if p.is_file() and fnmatch.fnmatch(p.name, pattern)
    )
    if len(found) > MAX_LIST:
        raise PermanentError(f"more than {MAX_LIST} files match")
    return found


def handle(ctx: StepContext) -> dict[str, object]:
    operation = str(ctx.inputs["operation"])
    if operation not in OPERATIONS:
        raise PermanentError("operation must be one of " + ", ".join(OPERATIONS))

    def place(value: object) -> Path:
        return resolve(ctx.work_dir, ctx.allowed_paths, str(value))

    source = place(ctx.inputs["path"])
    if operation in ("delete", "move") and is_root(ctx.work_dir, ctx.allowed_paths, source):
        raise PermanentError(f"{ctx.inputs['path']} is the attempt directory or an allowed folder itself")
    overwrite = bool(ctx.inputs.get("overwrite", False))
    pattern = str(ctx.inputs.get("pattern", "*"))
    recursive = bool(ctx.inputs.get("recursive", False))
    encoding = str(ctx.inputs.get("encoding", "utf-8"))
    try:
        if operation in ("copy", "move", "zip", "unzip"):
            if ctx.inputs.get("target") is None:
                raise PermanentError(f"{operation} needs a target")
            target = place(ctx.inputs["target"])
            if target.exists() and not overwrite and operation != "unzip":
                raise PermanentError(f"{ctx.inputs['target']} exists; set overwrite to replace it")
            if operation in ("copy", "move"):
                if not source.exists():
                    raise PermanentError(f"{ctx.inputs['path']} does not exist")
                target.parent.mkdir(parents=True, exist_ok=True)
                if source.is_dir():
                    if operation == "copy":
                        shutil.copytree(source, target, dirs_exist_ok=overwrite)
                    else:
                        shutil.move(source, target)
                elif operation == "copy":
                    shutil.copy2(source, target)
                else:
                    source.replace(target)
                ctx.log(f"{operation} done")
                return {"path": str(target)}
            if operation == "zip":
                members = files_under(source, pattern, recursive) if source.is_dir() else [source]
                target.parent.mkdir(parents=True, exist_ok=True)
                base = source if source.is_dir() else source.parent
                with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as archive:
                    for member in members:
                        archive.write(member, member.relative_to(base).as_posix())
                return {"path": str(target), "count": len(members)}
            return {"path": str(target), "count": unzip(source, target, overwrite)}
        if operation == "delete":
            if source.is_dir():
                shutil.rmtree(source)
            elif source.exists():
                source.unlink()
            else:
                raise PermanentError(f"{ctx.inputs['path']} does not exist")
            return {"path": str(source)}
        if operation == "list":
            if not source.is_dir():
                raise PermanentError(f"{ctx.inputs['path']} is not a folder")
            paths = [str(p) for p in files_under(source, pattern, recursive)]
            return {"paths": paths, "count": len(paths)}
        if operation == "read_text":
            text = read_text(source, encoding)
            return {"text": text, "size_bytes": source.stat().st_size}
        if operation == "write_text":
            if source.exists() and not overwrite:
                raise PermanentError(f"{ctx.inputs['path']} exists; set overwrite to replace it")
            size = write_text(source, str(ctx.inputs.get("text", "")), encoding)
            return {"path": str(source), "size_bytes": size}
        algorithm = str(ctx.inputs.get("algorithm", "sha256"))
        if algorithm not in ("sha256", "sha512", "md5"):
            raise PermanentError("algorithm must be sha256, sha512 or md5")
        digest = hashlib.new(algorithm, usedforsecurity=algorithm != "md5")
        with source.open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                digest.update(block)
        return {"hash": digest.hexdigest(), "size_bytes": source.stat().st_size}
    except FileNotFoundError:
        raise PermanentError(f"{ctx.inputs['path']} does not exist") from None
    except PermissionError as error:
        raise PermanentError(f"the operation is not allowed on {error.filename}") from None
    except OSError as error:
        raise TransientError(f"the file system failed: {type(error).__name__}: {error.strerror}") from None


def unzip(archive_path: Path, target: Path, overwrite: bool) -> int:
    """Extracts every entry inside ``target``; an entry that leaves it, or a bomb, fails the step."""
    try:
        archive = zipfile.ZipFile(archive_path)
    except zipfile.BadZipFile:
        raise PermanentError(f"{archive_path.name} is not a ZIP file") from None
    with archive:
        root = target.resolve()
        total = 0
        count = 0
        for info in archive.infolist():
            destination = (root / info.filename).resolve()
            if root != destination and root not in destination.parents:
                raise PermanentError(f"the entry {info.filename} leaves the target folder")
            total += info.file_size
            if total > MAX_EXPANDED:
                raise PermanentError(f"the archive expands to more than {MAX_EXPANDED} bytes")
            if info.is_dir():
                destination.mkdir(parents=True, exist_ok=True)
                continue
            if destination.exists() and not overwrite:
                raise PermanentError(f"{info.filename} exists in the target; set overwrite to replace it")
            destination.parent.mkdir(parents=True, exist_ok=True)
            with archive.open(info) as source, destination.open("wb") as out:
                shutil.copyfileobj(source, out)
            count += 1
        return count


if __name__ == "__main__":
    main(handle)
