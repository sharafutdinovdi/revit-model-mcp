"""Remove the local Model MCP data folders under LOCALAPPDATA."""

import argparse
import json
import os
import stat
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path

from revit_model_mcp.policy import policy_read_only_refusal

DIRECTORY_NAMES = ("RevitModelMcp", "revit-model-mcp")
# The add-in saves local copies of central models and new documents here.
DOCUMENT_FOLDERS = ("locals", "new")
REVIT_SUFFIXES = {".rvt", ".rfa"}


@dataclass
class CleanupResult:
    directories: list[str] = field(default_factory=list)
    existing: list[str] = field(default_factory=list)
    files: int = 0
    folders: int = 0
    revit_files: int = 0
    deleted_files: int = 0
    deleted_directories: int = 0
    cleared_directories: list[str] = field(default_factory=list)
    failed: list[dict[str, str]] = field(default_factory=list)
    dry_run: bool = False
    blocked: str = ""


LOCK_MESSAGE = (
    "Workstation read-only lock is active. Turn off read-only mode from the "
    "Model MCP ribbon first, then run cleanup again."
)


def local_app_data_root(local_app_data: Path | None = None) -> Path:
    if local_app_data is not None:
        return Path(local_app_data)
    configured = os.environ.get("LOCALAPPDATA")
    return Path(configured) if configured else Path.home() / "AppData" / "Local"


def data_directories(local_app_data: Path | None = None) -> list[Path]:
    root = local_app_data_root(local_app_data)
    return [root / name for name in DIRECTORY_NAMES]


def _is_link(path: Path) -> bool:
    if path.is_symlink():
        return True
    try:
        attributes = getattr(path.lstat(), "st_file_attributes", 0)
    except OSError:
        return False
    return bool(attributes & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0))


def _count(directory: Path) -> tuple[int, int]:
    files = folders = 0
    try:
        entries = list(os.scandir(directory))
    except OSError:
        return 0, 0
    for entry in entries:
        if _is_link(Path(entry.path)):
            files += 1
        elif entry.is_dir(follow_symlinks=False):
            sub_files, sub_folders = _count(Path(entry.path))
            files += sub_files
            folders += sub_folders + 1
        else:
            files += 1
    return files, folders


def _count_revit_files(directory: Path) -> int:
    if _is_link(directory):
        return 0
    return sum(
        Path(name).suffix.lower() in REVIT_SUFFIXES
        for _, _, names in os.walk(directory)
        for name in names
    )


def _scan(local_app_data: Path | None, dry_run: bool) -> CleanupResult:
    result = CleanupResult(dry_run=dry_run)
    for directory in data_directories(local_app_data):
        result.directories.append(str(directory))
        if not directory.exists() and not directory.is_symlink():
            continue
        if _is_link(directory):
            result.failed.append({"path": str(directory), "error": "Refusing to follow a link."})
            continue
        if not directory.is_dir():
            continue
        result.existing.append(str(directory))
        files, folders = _count(directory)
        result.files += files
        result.folders += folders
        result.revit_files += sum(
            _count_revit_files(directory / folder) for folder in DOCUMENT_FOLDERS
        )
    return result


def inspect_local_data(local_app_data: Path | None = None) -> CleanupResult:
    return _scan(local_app_data, True)


def _remove(path: Path, is_dir: bool, result: CleanupResult) -> None:
    try:
        if is_dir:
            path.rmdir()
            result.deleted_directories += 1
        else:
            path.unlink()
            result.deleted_files += 1
    except OSError as error:
        result.failed.append({"path": str(path), "error": str(error)})


def _remove_link(path: Path, result: CleanupResult) -> None:
    # A file symlink needs unlink; a Windows directory junction needs rmdir.
    # Neither touches the link target.
    try:
        try:
            path.unlink()
        except OSError:
            path.rmdir()
        result.deleted_files += 1
    except OSError as error:
        result.failed.append({"path": str(path), "error": str(error)})


def _remove_tree(directory: Path, result: CleanupResult) -> None:
    try:
        entries = list(os.scandir(directory))
    except OSError as error:
        result.failed.append({"path": str(directory), "error": str(error)})
        return
    for entry in entries:
        child = Path(entry.path)
        if _is_link(child):
            _remove_link(child, result)
        elif entry.is_dir(follow_symlinks=False):
            _remove_tree(child, result)
            _remove(child, True, result)
        else:
            _remove(child, False, result)


def clear_local_data(local_app_data: Path | None = None, dry_run: bool = False) -> CleanupResult:
    result = _scan(local_app_data, dry_run)
    if dry_run:
        return result
    if (local_app_data_root(local_app_data) / DIRECTORY_NAMES[0] / "read-only").exists():
        result.blocked = LOCK_MESSAGE
        return result
    if (refusal_text := policy_read_only_refusal()) is not None:
        result.blocked = refusal_text
        return result
    for name in result.existing:
        directory = Path(name)
        failures = len(result.failed)
        _remove_tree(directory, result)
        _remove(directory, True, result)
        if len(result.failed) == failures:
            result.cleared_directories.append(name)
    return result


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="revit-model-mcp clear-data")
    parser.add_argument("--yes", action="store_true", help="Delete without asking.")
    parser.add_argument("--dry-run", action="store_true", help="Show what would be removed.")
    parser.add_argument("--json", action="store_true", help="Print machine-readable output.")
    args = parser.parse_args(argv)
    preview = inspect_local_data()
    if not args.dry_run and not args.yes:
        if not sys.stdin.isatty():
            _warn_revit_files(preview, sys.stderr)
            print(
                "Refusing to delete local data without confirmation. "
                "Pass --yes to delete or --dry-run to preview.",
                file=sys.stderr,
            )
            return 2
        for name in preview.existing:
            print(name)
        _warn_revit_files(preview)
        if preview.existing:
            try:
                answer = input("Remove these local Model MCP data folders? [y/N] ")
            except EOFError:
                print(
                    "Refusing to delete local data without confirmation. "
                    "Pass --yes to delete or --dry-run to preview.",
                    file=sys.stderr,
                )
                return 2
            if answer.strip().lower() not in {"y", "yes"}:
                print("Nothing was removed.")
                return 1
    result = clear_local_data(dry_run=args.dry_run)
    if args.json:
        print(json.dumps(asdict(result), indent=2))
    elif result.blocked:
        print(result.blocked, file=sys.stderr)
    else:
        _print(result)
    if result.blocked:
        return 2
    if result.failed:
        if not args.json:
            print(
                "Some files could not be removed. Close Revit, then run "
                "`revit-model-mcp clear-data --yes` again.",
                file=sys.stderr,
            )
        return 1
    return 0


def _warn_revit_files(result: CleanupResult, file=None) -> None:
    if result.revit_files == 1:
        print(
            "1 Revit file in the locals and new folders will be deleted. Changes in it "
            "that you did not synchronize or save elsewhere will be lost.",
            file=file,
        )
    elif result.revit_files:
        print(
            f"{result.revit_files} Revit files in the locals and new folders will be deleted. "
            "Changes in them that you did not synchronize or save elsewhere will be lost.",
            file=file,
        )


def _print(result: CleanupResult) -> None:
    if not result.existing:
        print("No local Model MCP data folders found.")
        return
    if result.dry_run:
        print(f"Would remove {result.files} files and {result.folders} folders from:")
        for name in result.existing:
            print(f"  {name}")
        _warn_revit_files(result)
        return
    print(f"Removed {result.deleted_files} files and {result.deleted_directories} folders.")
    for entry in result.failed:
        print(f"  Could not remove {entry['path']}: {entry['error']}", file=sys.stderr)
