from __future__ import annotations

import json
import runpy
from pathlib import Path

import pytest

SCRIPT = runpy.run_path(str(Path(__file__).resolve().parents[2] / "build/ui_strings.py"))
ENGINE = SCRIPT["ENGINE"]


@pytest.fixture
def collect(tmp_path):
    def run(name: str, source: str):
        path = tmp_path / "src/App" / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(source, encoding="utf-8")
        return SCRIPT["collect"](tmp_path)

    return run


def test_csharp_texts(collect):
    texts = collect(
        "A.cs",
        r'''
        // Loc.T("comment")
        #region Loc.T("region")
        var a = Loc.T("Say \"hi\"\n");
        var b = Loc.F("Long " +
            "text {0}", Name('"', x));
        var c = $"{(ok ? Loc.T("In a hole") : "no")} {{Loc.T("text")}}";
        var d = Loc.T(@"C:\path ""x""", "noun");
        var e = Loc.SourceN("{0} view", "{0} views", list.Count(x => x > 1), "more");
        var f = "Loc.T(\"in a string\")";
        ''',
    )
    assert texts.errors == []
    assert set(texts.strings) == {
        'Say "hi"\n',
        "Long text {0}",
        "In a hole",
        'C:\\path "x" @noun',
    }
    assert texts.singulars == {"{0} views": "{0} view"}


@pytest.mark.parametrize(
    "call",
    [
        "Loc.T(name)",
        'Loc.T($"Hello {name}")',
        'Loc.T(ok ? "a" : "b")',
        'Loc.F("a" + name)',
        "names.Select(Loc.Source)",
        'Loc.N("{0} view", many, 2)',
    ],
)
def test_text_that_cannot_be_collected_fails(collect, call):
    assert len(collect("A.cs", f"var x = {call};").errors) == 1


def test_xaml_texts(collect):
    texts = collect(
        "A.xaml",
        r"""<Window xmlns:loc="clr-namespace:RevitModelMcp.Localization" Title="{loc:T Close}">
          <Button Content="{loc:T 'Save, then close'}" ToolTip="{loc:T Text='Don\'t save', Context=verb}"/>
          <Run><loc:T Text="An element"/></Run>
        </Window>""",
    )
    assert texts.errors == []
    assert set(texts.strings) == {"Close", "Save, then close", "Don't save @verb", "An element"}


def test_warnings_of_the_api_rules(tmp_path, collect):
    path = tmp_path / SCRIPT["GOTCHAS"]
    path.parent.mkdir(parents=True)
    path.write_text(
        '[{"ruleId": "a", "message": "Delete cascades.", "suggestedFix": "Preview first."}]'
    )
    assert collect("A.cs", 'Loc.T("Save");').strings == {
        "Save": {"A.cs"},
        "Delete cascades.": {"gotchas.json"},
    }


def test_language_errors(tmp_path, collect):
    texts = collect(
        "A.cs", 'Loc.F("Restart {0}"); Loc.T("Save"); Loc.N("{0} view", "{0} views", 2);'
    )
    path = tmp_path / "ru.json"
    data = {
        "language": "ru",
        "name": "Русский",
        "strings": {"Old": "Старое", "Restart {0}": "Перезапустите {1}"},
        "plurals": {"{0} views": ["{0} вид", ""]},
    }
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    errors = "\n".join(SCRIPT["check_language"](path, "ru", 3, texts))
    assert "missing in strings: 'Save'" in errors
    assert "unknown in strings: 'Old'" in errors
    assert "'Restart {0}' has other placeholders" in errors
    assert "needs 3 plural forms" in errors
    assert "sort the texts" not in errors


def test_stale_source_list_fails(tmp_path, collect):
    folder = tmp_path / ENGINE / "Languages"
    folder.mkdir(parents=True)
    texts = collect("A.cs", 'Loc.T("Save");')
    for name, content in SCRIPT["generated"](texts).items():
        (folder / name).write_text(content, encoding="utf-8")
    assert not [
        error for error in SCRIPT["check"](tmp_path, texts) if "source.json is stale" in error
    ]
    texts = collect("A.cs", 'Loc.T("Open");')
    assert [error for error in SCRIPT["check"](tmp_path, texts) if "source.json is stale" in error]
