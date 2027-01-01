import io
import json
import os

import pytest

from revit_model_mcp import data_cleanup
from revit_model_mcp.data_cleanup import clear_local_data, inspect_local_data


@pytest.fixture(autouse=True)
def empty_policy(monkeypatch):
    """The policy of the workstation must not change these tests."""
    monkeypatch.setattr("revit_model_mcp.policy.load_policy", dict)


def _populate(root):
    for name in data_cleanup.DIRECTORY_NAMES:
        nested = root / name / "Packs" / "deep"
        nested.mkdir(parents=True)
        (root / name / "settings.json").write_text("{}")
        (nested / "tool.json").write_text("{}")


def test_inspect_counts_files_and_folders(tmp_path):
    _populate(tmp_path)
    result = inspect_local_data(tmp_path)
    assert len(result.existing) == 2
    assert result.files == 4
    assert result.folders == 4
    assert (tmp_path / "RevitModelMcp" / "settings.json").exists()


def test_dry_run_removes_nothing(tmp_path):
    _populate(tmp_path)
    result = clear_local_data(tmp_path, dry_run=True)
    assert result.dry_run
    assert result.files == 4
    assert (tmp_path / "revit-model-mcp" / "settings.json").exists()


def test_clear_removes_both_folders(tmp_path):
    _populate(tmp_path)
    result = clear_local_data(tmp_path)
    assert result.deleted_files == 4
    assert result.deleted_directories == 6
    assert not result.failed
    assert len(result.cleared_directories) == 2
    assert not (tmp_path / "RevitModelMcp").exists()
    assert not (tmp_path / "revit-model-mcp").exists()


def test_missing_folders_are_not_an_error(tmp_path):
    result = clear_local_data(tmp_path)
    assert result.existing == []
    assert not result.failed
    assert len(result.directories) == 2


@pytest.mark.skipif(os.name == "nt", reason="symlink creation needs privileges on Windows")
def test_root_symlink_is_refused(tmp_path):
    outside = tmp_path / "outside"
    outside.mkdir()
    (outside / "keep.txt").write_text("x")
    root = tmp_path / "local"
    root.mkdir()
    (root / "RevitModelMcp").symlink_to(outside, target_is_directory=True)
    result = clear_local_data(root)
    assert (outside / "keep.txt").exists()
    assert len(result.failed) == 1
    assert "link" in result.failed[0]["error"]


def test_locked_file_does_not_block_the_rest(tmp_path, monkeypatch):
    _populate(tmp_path)
    locked = tmp_path / "RevitModelMcp" / "settings.json"
    original = data_cleanup.Path.unlink

    def unlink(self, *args, **kwargs):
        if self == locked:
            raise PermissionError("in use")
        return original(self, *args, **kwargs)

    monkeypatch.setattr(data_cleanup.Path, "unlink", unlink)
    result = clear_local_data(tmp_path)
    assert locked.exists()
    assert not (tmp_path / "revit-model-mcp").exists()
    assert any(entry["path"] == str(locked) for entry in result.failed)
    assert str(tmp_path / "RevitModelMcp") not in result.cleared_directories


def test_cli_refuses_without_yes_when_not_interactive(tmp_path, monkeypatch, capsys):
    _populate(tmp_path)
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path))
    monkeypatch.setattr("sys.stdin", io.StringIO(""))
    assert data_cleanup.main([]) == 2
    assert "--yes" in capsys.readouterr().err
    assert (tmp_path / "RevitModelMcp").exists()


def test_cli_yes_json(tmp_path, monkeypatch, capsys):
    _populate(tmp_path)
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path))
    assert data_cleanup.main(["--yes", "--json"]) == 0
    payload = json.loads(capsys.readouterr().out)
    assert payload["deleted_files"] == 4
    assert not (tmp_path / "RevitModelMcp").exists()


def test_cli_dry_run_json(tmp_path, monkeypatch, capsys):
    _populate(tmp_path)
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path))
    assert data_cleanup.main(["--dry-run", "--json"]) == 0
    payload = json.loads(capsys.readouterr().out)
    assert payload["dry_run"] is True
    assert (tmp_path / "RevitModelMcp").exists()


def _add_revit_files(root, *names):
    for name in names:
        path = root / "RevitModelMcp" / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("x")


def test_revit_files_are_counted_only_in_the_document_folders(tmp_path):
    _populate(tmp_path)
    assert inspect_local_data(tmp_path).revit_files == 0
    _add_revit_files(
        tmp_path,
        "locals/Tower_user.rvt",
        "locals/Tower_backup/Tower.RVT",
        "locals/readme.txt",
        "new/Project.rvt",
        "new/Door.rfa",
        "other/Sample.rvt",
    )
    assert inspect_local_data(tmp_path).revit_files == 4


@pytest.mark.parametrize(
    ("names", "warning"),
    [
        ([], None),
        (["locals/a.rvt"], "1 Revit file in the locals and new folders will be deleted."),
        (
            ["locals/a.rvt", "new/b.rvt"],
            "2 Revit files in the locals and new folders will be deleted.",
        ),
    ],
)
def test_cli_names_the_revit_files_before_deletion(tmp_path, monkeypatch, capsys, names, warning):
    _populate(tmp_path)
    _add_revit_files(tmp_path, *names)
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path))

    def check(text):
        assert (warning in text and "synchronize" in text) if warning else "Revit file" not in text

    assert data_cleanup.main(["--dry-run"]) == 0
    check(capsys.readouterr().out)
    assert data_cleanup.main(["--dry-run", "--json"]) == 0
    assert json.loads(capsys.readouterr().out)["revit_files"] == len(names)
    shown = []

    class Tty(io.StringIO):
        def isatty(self):
            return True

    def refuse(*_):
        shown.append(capsys.readouterr().out)
        return "n"

    monkeypatch.setattr("sys.stdin", Tty(""))
    monkeypatch.setattr("builtins.input", refuse)
    assert data_cleanup.main([]) == 1
    check(shown[0])
    assert all((tmp_path / "RevitModelMcp" / name).exists() for name in names)


def test_cli_failure_advises_closing_revit(tmp_path, monkeypatch, capsys):
    _populate(tmp_path)
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path))
    original = data_cleanup.Path.unlink

    def unlink(self, *args, **kwargs):
        if self.name == "settings.json":
            raise PermissionError("in use")
        return original(self, *args, **kwargs)

    monkeypatch.setattr(data_cleanup.Path, "unlink", unlink)
    assert data_cleanup.main(["--yes"]) == 1
    assert "Close Revit" in capsys.readouterr().err


def test_cli_eof_on_prompt_returns_2_and_keeps_data(tmp_path, monkeypatch, capsys):
    _populate(tmp_path)
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path))

    class Tty(io.StringIO):
        def isatty(self):
            return True

    def eof(*args):
        raise EOFError

    monkeypatch.setattr("sys.stdin", Tty(""))
    monkeypatch.setattr("builtins.input", eof)
    assert data_cleanup.main([]) == 2
    assert "--yes" in capsys.readouterr().err
    assert (tmp_path / "RevitModelMcp" / "settings.json").exists()


def _all_files(root):
    return [p for p in root.rglob("*") if p.is_file()]


def test_read_only_lock_blocks_cleanup(tmp_path, monkeypatch, capsys):
    _populate(tmp_path)
    (tmp_path / "RevitModelMcp" / "read-only").write_text("lock")
    (tmp_path / "RevitModelMcp" / "read-only.guard").write_text("guard")
    before = len(_all_files(tmp_path))
    result = clear_local_data(tmp_path)
    assert result.blocked == data_cleanup.LOCK_MESSAGE
    assert len(_all_files(tmp_path)) == before
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path))
    assert data_cleanup.main(["--yes"]) == 2
    assert "read-only lock is active" in capsys.readouterr().err
    assert len(_all_files(tmp_path)) == before


def test_read_only_policy_blocks_cleanup(tmp_path, monkeypatch):
    _populate(tmp_path)
    before = len(_all_files(tmp_path))
    monkeypatch.setattr("revit_model_mcp.policy.load_policy", lambda: {"ReadOnly": True})
    result = clear_local_data(tmp_path)
    assert result.blocked
    assert len(_all_files(tmp_path)) == before


def test_without_lock_everything_including_guard_is_removed(tmp_path):
    _populate(tmp_path)
    (tmp_path / "RevitModelMcp" / "read-only.guard").write_text("guard")
    result = clear_local_data(tmp_path)
    assert not result.blocked
    assert _all_files(tmp_path) == []
    assert not (tmp_path / "RevitModelMcp").exists()


@pytest.mark.skipif(os.name != "nt", reason="junctions are Windows only")
def test_nested_junction_is_removed_without_touching_target(tmp_path):
    import _winapi

    outside = tmp_path / "outside"
    outside.mkdir()
    (outside / "keep.txt").write_text("x")
    root = tmp_path / "local"
    (root / "RevitModelMcp" / "Packs").mkdir(parents=True)
    _winapi.CreateJunction(str(outside), str(root / "RevitModelMcp" / "Packs" / "link"))
    result = clear_local_data(root)
    assert not result.failed
    assert (outside / "keep.txt").exists()
    assert not (root / "RevitModelMcp").exists()
