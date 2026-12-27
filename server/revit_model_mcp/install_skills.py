"""Install the built-in Model MCP agent skill into AI client skill folders."""

import argparse
import hashlib
import os
import stat
import tempfile
from pathlib import Path

SKILL_NAME = "revit-model-mcp"
SKILL_SOURCE = Path(__file__).parent / "skills" / SKILL_NAME / "SKILL.md"

# SHA-256 of the skill in every release, also in AgentSkillInstaller.cs. A file with one of these
# was not edited by the user. When SKILL.md changes, add its hash and keep the earlier ones.
RELEASED_CONTENT = {
    "9c0b24007da97b4cdf9ccb9029e535215f084e0b2503c2754a6d9b8b7d8bf7c6",  # 3.1.0
    "0ba35dd787e6ed434b07977abf43760800a1011d827f322470cfbc2e5179df50",  # 3.2.0
    "005326ebca25375daa288f9ba6704d31e28024a937c3fc21dcbf46c653f260f5",  # 4.0.0
}

# client -> (config folder probed for auto-detection, skills root), relative to home
CLIENTS: dict[str, tuple[str, str]] = {
    "claude": (".claude", ".claude/skills"),
    "codex": (".codex", ".codex/skills"),
    "cursor": (".cursor", ".cursor/skills"),
    "antigravity": (".gemini/antigravity", ".gemini/antigravity/skills"),
    "vscode": (".copilot", ".copilot/skills"),
}


def _client_folders(home: Path, client: str, codex_home: Path | None) -> tuple[Path, Path, Path]:
    """Return the folder below which links are refused, the probed config folder and the skills root."""
    if client == "codex" and codex_home:
        return codex_home, codex_home, codex_home / "skills"
    probe, skills = CLIENTS[client]
    return home, home / probe, home / skills


def skill_path(home: Path, client: str, codex_home: Path | None = None) -> Path:
    return _client_folders(home, client, codex_home)[2] / SKILL_NAME / "SKILL.md"


def _is_link(path: Path) -> bool:
    if path.is_symlink():
        return True
    try:
        attributes = os.lstat(path).st_file_attributes  # type: ignore[attr-defined]
    except (AttributeError, OSError):
        return False
    return bool(attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def _check_no_links(home: Path, target: Path) -> None:
    """Refuse a target whose folders below home or whose file is a link."""
    current = target
    while current != home and current != current.parent:
        if current.exists() or current.is_symlink():
            if _is_link(current):
                raise OSError(f"{current} is a symbolic link or reparse point")
        current = current.parent


def install_skill(
    home: Path, client: str, *, dry_run: bool, force: bool, codex_home: Path | None = None
) -> str:
    """Return a status line for one client; replaces a file of an earlier release, never a modified one
    without force."""
    target = skill_path(home, client, codex_home)
    root = _client_folders(home, client, codex_home)[0]
    content = SKILL_SOURCE.read_bytes()
    try:
        _check_no_links(root, target)
        existing = target.read_bytes() if target.is_file() else None
        if existing == content:
            return f"{client}: up-to-date ({target})"
        released = existing is not None and hashlib.sha256(existing).hexdigest() in RELEASED_CONTENT
        if existing is not None and not force and not released:
            return f"{client}: skipped (modified) ({target}); use --force to overwrite"
        verb = "would install" if existing is None else "would overwrite"
        if dry_run:
            return f"{client}: {verb} ({target})"
        target.parent.mkdir(parents=True, exist_ok=True)
        _check_no_links(root, target)
        handle, temporary = tempfile.mkstemp(dir=target.parent, prefix=".SKILL-")
        try:
            with os.fdopen(handle, "wb") as stream:
                stream.write(content)
            os.replace(temporary, target)
        except BaseException:
            Path(temporary).unlink(missing_ok=True)
            raise
        return f"{client}: {'installed' if existing is None else 'updated'} ({target})"
    except OSError as error:
        return f"{client}: failed ({error})"


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(prog="revit-model-mcp install-skills")
    parser.add_argument("--client", choices=["all", *CLIENTS], default="all")
    parser.add_argument("--dry-run", action="store_true", help="Show planned actions only.")
    parser.add_argument("--force", action="store_true", help="Overwrite a modified SKILL.md.")
    parser.add_argument("--home", type=Path, default=None, help="Home folder (default: user home).")
    args = parser.parse_args(argv)
    home = args.home or Path(os.environ.get("REVIT_MCP_HOME") or Path.home())
    # An explicit --home names a whole other profile, so this user's CODEX_HOME does not apply to it.
    codex = None if args.home else os.environ.get("CODEX_HOME")
    codex_home = Path(codex) if codex and codex.strip() else None
    if args.client == "all":
        clients = [name for name in CLIENTS if _client_folders(home, name, codex_home)[1].is_dir()]
        if not clients:
            print(
                "No supported AI client folders found. Run again with "
                f"--client <{'|'.join(CLIENTS)}> to install for one client."
            )
            return 0
    else:
        clients = [args.client]
    results = [
        install_skill(home, c, dry_run=args.dry_run, force=args.force, codex_home=codex_home)
        for c in clients
    ]
    for line in results:
        print(line)
    return 1 if any(": failed" in line for line in results) else 0
