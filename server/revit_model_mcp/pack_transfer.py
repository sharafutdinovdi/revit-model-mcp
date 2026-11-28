from __future__ import annotations

import base64
import hashlib
import os
import re
import stat
import uuid
from contextlib import ExitStack, contextmanager
from pathlib import Path
from typing import Annotated

from mcp.server.mcpserver.exceptions import ToolError
from pydantic import BaseModel, ConfigDict, Field, model_validator

PACK_LIMIT = 16 * 1024 * 1024
INPUT_LIMIT = 50_000_000
CHUNK_BYTES = 128 * 1024
EXCHANGE_ROOT = "REVIT_MCP_EXCHANGE_ROOT"
DIGEST_PATTERN = r"^[a-f0-9]{64}$"
ID_PATTERN = r"[a-f0-9]{32}"
PACK_SUFFIX = ".mcptools.json"

Digest = Annotated[str, Field(pattern=DIGEST_PATTERN)]


class ClosedModel(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)

    @model_validator(mode="before")
    @classmethod
    def omit_nulls(cls, values):
        if isinstance(values, dict) and any(value is None for value in values.values()):
            raise ValueError("Omit optional fields instead of supplying null.")
        return values


class InputFile(ClosedModel):
    file: str
    sha256: Digest


def safe_name(name: str) -> bool:
    return (
        bool(name)
        and len(name) <= 240
        and not name.endswith((" ", "."))
        and not any(ord(char) < 32 or char in '\\/:<>"|?*' for char in name)
        and not re.fullmatch(
            r"(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])",
            name.partition(".")[0].rstrip(" ").upper(),
        )
    )


def exchange_root() -> Path:
    configured = os.environ.get(EXCHANGE_ROOT)
    return (
        Path(configured).expanduser()
        if configured
        else Path.home() / "Documents" / "Model MCP" / "Packs"
    )


def exchange_error(reason: str) -> ToolError:
    return ToolError(f"{reason} Put the pack file in this folder: {exchange_root()}.")


def client_path(reference: str, http: bool, *, folder: bool = False) -> Path:
    root = exchange_root()
    if not root.is_absolute() or not all(safe_name(part) for part in root.parts[1:]):
        raise exchange_error(f"{EXCHANGE_ROOT} must be a safe absolute local folder.")
    if not reference or reference.startswith(("//", "\\")) or "\0" in reference:
        raise exchange_error("Invalid client exchange file reference.")
    if http and not (safe_name(reference) or (folder and reference == ".")):
        raise exchange_error("HTTP exchange references require a safe basename.")
    candidate = Path(reference)
    path = candidate if candidate.is_absolute() else root / candidate
    if (
        not path.is_relative_to(root)
        or not all(safe_name(part) for part in path.parts[1:])
        or (not folder and path == root)
        or (os.name == "nt" and not re.fullmatch(r"[a-zA-Z]:\\", path.anchor))
        or path.anchor == "//"
    ):
        raise exchange_error("The reference must stay inside the client exchange folder.")
    return path


def file_path(reference: str, http: bool, extensions: tuple[str, ...]) -> Path:
    path = client_path(reference, http)
    if not path.name.lower().endswith(extensions):
        raise exchange_error(f"Expected a file ending in {', '.join(extensions)}.")
    return path


@contextmanager
def _windows_handle(path: Path, *, directory: bool):
    import ctypes
    from ctypes import wintypes

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateFileW.argtypes = (
        wintypes.LPCWSTR,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.LPVOID,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.HANDLE,
    )
    kernel.CreateFileW.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    kernel.GetFileInformationByHandleEx.argtypes = (
        wintypes.HANDLE,
        ctypes.c_int,
        wintypes.LPVOID,
        wintypes.DWORD,
    )
    kernel.GetDriveTypeW.argtypes = (wintypes.LPCWSTR,)
    if path == Path(path.anchor) and kernel.GetDriveTypeW(path.anchor) not in (2, 3):
        raise OSError("The client exchange drive is not local.")
    kernel.GetFileType.argtypes = (wintypes.HANDLE,)
    # Open the reparse point itself. Holding ancestor handles without delete sharing pins the path.
    handle = kernel.CreateFileW(
        str(path),
        0x80 if directory else 0x80000000,
        3 if directory else 1,
        None,
        3,
        0x00200000 | (0x02000000 if directory else 0),
        None,
    )
    if handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        info = (wintypes.DWORD * 2)()
        if not kernel.GetFileInformationByHandleEx(handle, 9, info, ctypes.sizeof(info)):
            raise ctypes.WinError(ctypes.get_last_error())
        if info[0] & 0x400 or bool(info[0] & 0x10) != directory or kernel.GetFileType(handle) != 1:
            raise OSError("Expected a local directory or regular file without reparse points.")
        if directory:
            yield handle
        else:
            import msvcrt

            fd = msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY)
            handle = None
            try:
                yield fd
            finally:
                os.close(fd)
    finally:
        if handle is not None:
            kernel.CloseHandle(handle)


@contextmanager
def directory(path: Path):
    try:
        with ExitStack() as stack:
            if os.name == "nt":
                for parent in (*reversed(path.parents), path):
                    stack.enter_context(_windows_handle(parent, directory=True))
                yield None
                return
            flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
            fd = os.open(path.anchor, flags)
            stack.callback(os.close, fd)
            for part in path.parts[1:]:
                fd = os.open(part, flags, dir_fd=fd)
                stack.callback(os.close, fd)
            yield fd
    except OSError as error:
        raise exchange_error(
            "The client exchange directory or file is unavailable or unsafe."
        ) from error


def ensure_exchange_root() -> None:
    root = exchange_root()
    if not os.environ.get(EXCHANGE_ROOT):
        home = Path.home()
        for part in ("Documents", "Model MCP", "Packs"):
            child = home / part
            with directory(home) as parent:
                try:
                    os.mkdir(child if parent is None else part, mode=0o700, dir_fd=parent)
                except FileExistsError:
                    pass
            home = child
    with directory(root) as parent:
        if parent is not None:
            info = os.fstat(parent)
            if info.st_uid != os.geteuid() or info.st_mode & 0o022:
                raise exchange_error("The exchange folder must be writable only by its owner.")


def _stat(path: Path, fd: int | None):
    return path.lstat() if fd is None else os.stat(path.name, dir_fd=fd, follow_symlinks=False)


def destination_binding(path: Path, fd: int | None) -> str:
    parent = path.parent.stat() if fd is None else os.fstat(fd)
    try:
        _stat(path, fd)
    except FileNotFoundError:
        return hashlib.sha256(
            f"{os.path.normcase(str(path))}\0{parent.st_dev}\0{parent.st_ino}".encode()
        ).hexdigest()
    raise exchange_error("The client exchange destination already exists.")


@contextmanager
def _input_handle(path: Path, parent: int | None):
    if parent is None:
        with _windows_handle(path, directory=False) as fd:
            yield fd
        return
    fd = os.open(path.name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=parent)
    try:
        yield fd
    finally:
        os.close(fd)


def _identity(info, windows: bool, *, path_stat: bool = False) -> tuple:
    fields = (info.st_dev, info.st_ino, info.st_size)
    if windows and path_stat:
        return fields
    return (*fields, info.st_mtime_ns, info.st_ctime_ns)


def read_snapshot(path: Path, digest: str, limit: int) -> bytes:
    with directory(path.parent) as parent, _input_handle(path, parent) as fd:
        before = os.fstat(fd)
        if (
            not stat.S_ISREG(before.st_mode)
            or before.st_nlink != 1
            or not 0 < before.st_size <= limit
        ):
            raise exchange_error(
                "Exchange input must be a nonempty regular file within the size limit."
            )
        with os.fdopen(fd, "rb", closefd=False) as stream:
            content = stream.read(before.st_size + 1)
        after = os.fstat(fd)
        current = _stat(path, parent)
        if (
            len(content) != before.st_size
            or _identity(after, os.name == "nt") != _identity(before, os.name == "nt")
            # Windows path stat can report stale timestamps while the open handle (which blocks
            # delete and rename) is authoritative, so the path is checked by identity and size.
            or _identity(current, os.name == "nt", path_stat=True)
            != _identity(before, os.name == "nt", path_stat=True)
            or hashlib.sha256(content).hexdigest() != digest
        ):
            raise exchange_error(
                "The exchange file changed or does not match the supplied SHA-256."
            )
        return content


def checked_artifact(value: object, limit: int) -> dict:
    if (
        not isinstance(value, dict)
        or set(value) != {"artifactId", "name", "sha256", "bytes"}
        or not isinstance(value["artifactId"], str)
        or not re.fullmatch(ID_PATTERN, value["artifactId"])
        or not isinstance(value["name"], str)
        or not safe_name(value["name"])
        or not isinstance(value["sha256"], str)
        or not re.fullmatch(DIGEST_PATTERN, value["sha256"])
        or type(value["bytes"]) is not int
        or not 0 <= value["bytes"] <= limit
    ):
        raise ToolError("Revit returned an invalid managed artifact.")
    return value


async def stage(send, transfer_id: str, path: Path, digest: str, content: bytes, input_name=None):
    for offset in range(0, len(content), CHUNK_BYTES):
        chunk = content[offset : offset + CHUNK_BYTES]
        data = await send(
            "pack-stage",
            transferId=transfer_id,
            name=path.name,
            sha256=digest,
            bytes=len(content),
            offset=offset,
            data=base64.b64encode(chunk).decode("ascii"),
            **({"inputName": input_name} if input_name is not None else {}),
        )
        if offset + len(chunk) < len(content):
            if data.get("status") != "staging":
                raise ToolError("Revit did not accept the staged chunk.")
        else:
            artifact = checked_artifact(data.get("artifact"), len(content))
            if data.get("status") != "staged" or (
                artifact["name"],
                artifact["sha256"],
                artifact["bytes"],
            ) != (path.name, digest, len(content)):
                raise ToolError("The staged artifact does not match the reviewed input.")
            return artifact
    raise ToolError("An empty file cannot be staged.")


async def fetch(send, artifact: dict, stream) -> None:
    digest = hashlib.sha256()
    for offset in range(0, max(1, artifact["bytes"]), CHUNK_BYTES):
        result = await send("pack-fetch", artifactId=artifact["artifactId"], offset=offset)
        encoded = result.get("data")
        length = min(CHUNK_BYTES, artifact["bytes"] - offset)
        if (
            result.get("status") != "ok"
            or result.get("artifact") != artifact
            or not isinstance(encoded, str)
            or len(encoded) != 4 * ((length + 2) // 3)
        ):
            raise ToolError("Revit returned an invalid artifact chunk.")
        try:
            chunk = base64.b64decode(encoded, validate=True)
        except ValueError as error:
            raise ToolError("Revit returned malformed Base64 artifact data.") from error
        if len(chunk) != length:
            raise ToolError("Revit returned an incomplete artifact chunk.")
        digest.update(chunk)
        stream.write(chunk)
    if digest.hexdigest() != artifact["sha256"]:
        raise ToolError("The artifact does not match the receipt SHA-256.")


async def publish(send, artifact: dict, path: Path, parent: int | None) -> dict:
    temporary = f".rmm-{uuid.uuid4().hex}.tmp"
    source = path.with_name(temporary) if parent is None else Path(temporary)
    target = path if parent is None else Path(path.name)
    descriptor = os.open(
        source,
        os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0),
        0o600,
        dir_fd=parent,
    )
    try:
        with os.fdopen(descriptor, "wb") as stream:
            await fetch(send, artifact, stream)
            stream.flush()
            os.fsync(stream.fileno())
        try:
            if parent is None:
                os.link(source, target)
            else:
                os.link(source, target, src_dir_fd=parent, dst_dir_fd=parent, follow_symlinks=False)
        except FileExistsError as error:
            raise exchange_error("The client exchange destination already exists.") from error
    finally:
        os.unlink(source, dir_fd=parent)
    return {"name": path.name, "sha256": artifact["sha256"], "bytes": artifact["bytes"]}
