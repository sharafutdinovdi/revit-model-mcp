import hashlib
import shutil
import subprocess
import zipfile
from pathlib import Path

import pytest

from revit_model_mcp import install_skills
from revit_model_mcp.install_skills import CLIENTS, SKILL_SOURCE, main, skill_path


def run(home: Path, *args: str) -> int:
    return main(["--home", str(home), *args])


def test_all_detects_only_existing_client_folders(tmp_path, capsys):
    (tmp_path / ".claude").mkdir()
    (tmp_path / ".gemini" / "antigravity").mkdir(parents=True)
    assert run(tmp_path) == 0
    assert skill_path(tmp_path, "claude").read_bytes() == SKILL_SOURCE.read_bytes()
    assert skill_path(tmp_path, "antigravity").is_file()
    assert not skill_path(tmp_path, "codex").exists()
    assert "installed" in capsys.readouterr().out


def test_all_without_clients_explains_next_step(tmp_path, capsys):
    assert run(tmp_path) == 0
    assert "--client" in capsys.readouterr().out
    assert not any(tmp_path.iterdir())


def test_explicit_client_creates_directories(tmp_path):
    assert run(tmp_path, "--client", "codex") == 0
    assert skill_path(tmp_path, "codex").read_bytes() == SKILL_SOURCE.read_bytes()


@pytest.mark.parametrize("client", CLIENTS)
def test_paths_per_client(tmp_path, client):
    expected = {
        "claude": ".claude/skills",
        "codex": ".codex/skills",
        "cursor": ".cursor/skills",
        "antigravity": ".gemini/antigravity/skills",
        "vscode": ".copilot/skills",
    }[client]
    assert skill_path(tmp_path, client) == tmp_path / expected / "revit-model-mcp" / "SKILL.md"


@pytest.mark.parametrize("client", ["all", "codex"])
def test_codex_home_replaces_the_profile_folder(tmp_path, monkeypatch, client):
    home, codex = tmp_path / "home", tmp_path / "codex"
    (home / ".codex").mkdir(parents=True)
    codex.mkdir()
    monkeypatch.setenv("REVIT_MCP_HOME", str(home))
    monkeypatch.setenv("CODEX_HOME", str(codex))
    assert main(["--client", client]) == 0
    assert (codex / "skills/revit-model-mcp/SKILL.md").read_bytes() == SKILL_SOURCE.read_bytes()
    assert not any((home / ".codex").iterdir())


@pytest.mark.parametrize("empty", ["", "   "])
def test_empty_codex_home_and_explicit_home_use_the_profile_folder(tmp_path, monkeypatch, empty):
    monkeypatch.chdir(tmp_path)
    monkeypatch.setenv("REVIT_MCP_HOME", str(tmp_path / "a"))
    monkeypatch.setenv("CODEX_HOME", empty)
    assert main(["--client", "codex"]) == 0
    assert skill_path(tmp_path / "a", "codex").is_file()
    monkeypatch.setenv("CODEX_HOME", str(tmp_path / "codex"))
    assert run(tmp_path / "b", "--client", "codex") == 0
    assert skill_path(tmp_path / "b", "codex").is_file()
    assert not (tmp_path / "codex").exists()


def test_link_below_codex_home_is_rejected(tmp_path, monkeypatch, capsys):
    codex, outside = tmp_path / "codex", tmp_path / "outside"
    codex.mkdir()
    outside.mkdir()
    try:
        (codex / "skills").symlink_to(outside, target_is_directory=True)
    except OSError:
        pytest.skip("symlinks unavailable")
    monkeypatch.setenv("REVIT_MCP_HOME", str(tmp_path / "home"))
    monkeypatch.setenv("CODEX_HOME", str(codex))
    assert main(["--client", "codex"]) == 1
    assert "failed" in capsys.readouterr().out
    assert not any(outside.iterdir())


def test_rerun_is_up_to_date(tmp_path, capsys):
    run(tmp_path, "--client", "cursor")
    capsys.readouterr()
    assert run(tmp_path, "--client", "cursor") == 0
    assert "up-to-date" in capsys.readouterr().out


def test_modified_file_skipped_then_forced(tmp_path, capsys):
    run(tmp_path, "--client", "claude")
    target = skill_path(tmp_path, "claude")
    target.write_text("mine")
    capsys.readouterr()
    assert run(tmp_path, "--client", "claude") == 0
    assert "skipped (modified)" in capsys.readouterr().out
    assert target.read_text() == "mine"
    assert run(tmp_path, "--client", "claude", "--force") == 0
    assert target.read_bytes() == SKILL_SOURCE.read_bytes()


def test_file_of_an_earlier_release_is_updated(tmp_path, capsys):
    target = skill_path(tmp_path, "claude")
    target.parent.mkdir(parents=True)
    target.write_bytes((Path(__file__).parent / "data" / "agent-skill-3.1.0.md").read_bytes())
    assert run(tmp_path, "--client", "claude") == 0
    assert "claude: updated" in capsys.readouterr().out
    assert target.read_bytes() == SKILL_SOURCE.read_bytes()


def test_current_skill_will_be_recognised_by_later_releases():
    content = SKILL_SOURCE.read_bytes()
    assert hashlib.sha256(content).hexdigest() in install_skills.RELEASED_CONTENT


def test_dry_run_writes_nothing(tmp_path, capsys):
    assert run(tmp_path, "--client", "vscode", "--dry-run") == 0
    assert "would install" in capsys.readouterr().out
    assert not any(tmp_path.iterdir())


def test_symlink_target_rejected(tmp_path, capsys):
    outside = tmp_path / "outside.md"
    outside.write_text("x")
    home = tmp_path / "home"
    target = skill_path(home, "codex")
    target.parent.mkdir(parents=True)
    try:
        target.symlink_to(outside)
    except OSError:
        pytest.skip("symlinks unavailable")
    assert run(home, "--client", "codex", "--force") == 1
    assert "failed" in capsys.readouterr().out
    assert outside.read_text() == "x"


def test_skill_has_frontmatter_and_no_dashes():
    text = SKILL_SOURCE.read_text(encoding="utf-8")
    assert text.startswith("---\nname: revit-model-mcp\ndescription: ")
    assert "\u2014" not in text and "\u2013" not in text


def test_wheel_contains_skill(tmp_path):
    uv = shutil.which("uv")
    if uv is None:
        pytest.skip("uv unavailable")
    root = Path(install_skills.__file__).parents[1]
    result = subprocess.run(
        [uv, "build", "--wheel", "--out-dir", str(tmp_path)],
        cwd=root,
        capture_output=True,
        text=True,
    )
    if result.returncode != 0:
        pytest.skip(f"build unavailable: {result.stderr[-200:]}")
    wheel = next(tmp_path.glob("*.whl"))
    with zipfile.ZipFile(wheel) as archive:
        assert "revit_model_mcp/skills/revit-model-mcp/SKILL.md" in archive.namelist()


def test_skill_guides_api_lookup_and_dry_run_scripts():
    text = SKILL_SOURCE.read_text(encoding="utf-8")
    section = text.split("## API lookup and scripts", 1)[1].split("\n## ", 1)[0]
    for term in ("`revit_api_lookup`", "`gotchas`", "`revit_execute_code`", "`dry_run: true`"):
        assert term in section
    for term in ("`scriptWarnings`", "`blastRadius`"):
        assert term in section
    assert "\u2014" not in text and "\u2013" not in text
