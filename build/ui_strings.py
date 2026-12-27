"""Collect the English interface texts and check the language files against them."""

from __future__ import annotations

import argparse
import json
import re
import sys
import xml.etree.ElementTree as ET
from collections.abc import Iterator
from pathlib import Path
from typing import NamedTuple

ROOT = Path(__file__).resolve().parents[1]
ENGINE = Path("src/RevitModelMcp.Core/Localization")
LANGUAGES = {
    "uk": 3,
    "ru": 3,
    "de": 2,
    "es": 2,
    "cs": 3,
    "fr": 2,
    "it": 2,
    "pl": 3,
    "pt-BR": 2,
    "zh-Hans": 1,
    "ja": 1,
    "ko": 1,
}
CALLS = {"T", "F", "N", "Source", "SourceN"}
GOTCHAS = Path("src/RevitModelMcp.Core/Control/gotchas.json")
XAML_EXTENSION = Path("src/RevitModelMcp.Addin/Localization/TExtension.cs")
XAML_ELEMENT = "{clr-namespace:RevitModelMcp.Localization}T"
PLACEHOLDER = re.compile(r"\{\d+(?:[,:][^{}]*)?\}")
STRING_START = re.compile(r'(?:\$+@?|@\$?)?"')
ESCAPES = {
    "n": "\n",
    "t": "\t",
    "r": "\r",
    "0": "\0",
    "a": "\a",
    "b": "\b",
    "f": "\f",
    "v": "\v",
}


class Token(NamedTuple):
    kind: str
    text: str
    line: int


class Texts:
    """The texts found in the sources, with the names of the files that use them."""

    def __init__(self) -> None:
        self.strings: dict[str, set[str]] = {}
        self.plurals: dict[str, set[str]] = {}
        self.singulars: dict[str, str] = {}
        self.errors: list[str] = []

    def add(self, text: str, file: Path, context: str | None = None) -> None:
        key = text if context is None else f"{text} @{context}"
        self.strings.setdefault(key, set()).add(file.name)

    def add_plural(self, one: str, many: str, file: Path, line: int) -> None:
        if self.singulars.setdefault(many, one) != one:
            self.errors.append(
                f"{file}:{line}: {many!r} is used with two different singular texts."
            )
        if not set(PLACEHOLDER.findall(one)) <= set(PLACEHOLDER.findall(many)):
            self.errors.append(
                f"{file}:{line}: {one!r} has a placeholder that {many!r} lacks."
            )
        self.plurals.setdefault(many, set()).add(file.name)


def raw_text(content: str) -> str:
    """Remove the first and last line and the indentation of a multi-line raw string."""
    if "\n" not in content:
        return content
    lines = content.replace("\r\n", "\n").split("\n")
    indent = len(lines[-1])
    return "\n".join(line[indent:] for line in lines[1:-1])


class CSharp:
    """Split C# into tokens. Code inside interpolated strings is included."""

    def __init__(self, source: str) -> None:
        self.source = source
        self.position = 0
        self.tokens: list[Token] = []
        self.code(None)

    def emit(self, kind: str, text: str, start: int) -> None:
        self.tokens.append(Token(kind, text, self.source.count("\n", 0, start) + 1))

    def code(self, closing: str | None) -> None:
        source, depth = self.source, 0
        while self.position < len(source):
            start, character = self.position, source[self.position]
            if closing and depth == 0 and source.startswith(closing, start):
                self.position += len(closing)
                return
            if character.isspace():
                self.position += 1
            elif source.startswith("//", start) or (
                character == "#"
                and not source[source.rfind("\n", 0, start) + 1 : start].strip()
            ):
                end = source.find("\n", start)
                self.position = len(source) if end < 0 else end
            elif source.startswith("/*", start):
                self.position = source.index("*/", start) + 2
            elif character == "'":
                self.position = (
                    re.compile(r"'(?:\\.[^']*|[^\\])'").match(source, start).end()
                )
                self.emit("char", "", start)
            elif opening := STRING_START.match(source, start):
                self.string(opening.group()[:-1])
            elif name := re.compile(r"@?\w+").match(source, start):
                self.position = name.end()
                self.emit("name", name.group(), start)
            else:
                depth += (character in "([{") - (character in ")]}")
                self.position += 1
                self.emit("mark", character, start)

    def string(self, prefix: str) -> None:
        source, start = self.source, self.position
        self.position += len(prefix)
        quotes = len(re.compile('"+').match(source, self.position).group())
        raw = quotes >= 3
        if not raw:
            quotes = 1
        self.position += quotes
        dollars, verbatim = prefix.count("$"), "@" in prefix
        parts: list[str] = []
        slot = len(self.tokens)
        while True:
            here = self.position
            character = source[here]
            if source.startswith('"' * quotes, here):
                if verbatim and source.startswith('""', here):
                    parts.append('"')
                    self.position += 2
                    continue
                while raw and source.startswith('"' * (quotes + 1), self.position):
                    parts.append('"')
                    self.position += 1
                self.position += quotes
                break
            if dollars and character in "{}":
                braces = len(
                    re.compile(re.escape(character) + "+").match(source, here).group()
                )
                if raw and braces < dollars or not raw and braces >= 2:
                    parts.append(character)
                    self.position += braces if raw else 2
                    continue
                self.position += braces if raw else 1
                self.emit("mark", "(", here)
                self.code("}" * dollars if raw else "}")
                self.emit("mark", ")", here)
                continue
            if character == "\\" and not verbatim and not raw:
                self.position += 2
                following = source[here + 1]
                if following in "xuU":
                    digits = {"x": "{1,4}", "u": "{4}", "U": "{8}"}[following]
                    code = re.compile(f"[0-9a-fA-F]{digits}").match(
                        source, self.position
                    )
                    parts.append(chr(int(code.group(), 16)))
                    self.position = code.end()
                else:
                    parts.append(ESCAPES.get(following, following))
                continue
            parts.append(character)
            self.position += 1
        text = "".join(parts)
        line = source.count("\n", 0, start) + 1
        kind = "interpolated" if dollars else "string"
        self.tokens.insert(slot, Token(kind, raw_text(text) if raw else text, line))


def arguments(tokens: list[Token], position: int) -> list[list[Token]]:
    """Split the arguments of a call. The position is just after its opening parenthesis."""
    result: list[list[Token]] = [[]]
    depth = 0
    for token in tokens[position:]:
        if token.kind == "mark":
            if token.text in "([{":
                depth += 1
            elif token.text in ")]}":
                if depth == 0:
                    break
                depth -= 1
            elif token.text == "," and depth == 0:
                result.append([])
                continue
        result[-1].append(token)
    return result


def literal(tokens: list[Token]) -> str | None:
    """Return the value of a literal or of literals joined with +, else None."""
    if len(tokens) % 2 == 0:
        return None
    for index, token in enumerate(tokens):
        if index % 2 == 0 and token.kind != "string":
            return None
        if index % 2 == 1 and token.text != "+":
            return None
    return "".join(token.text for token in tokens[::2])


def collect_csharp(source: str, file: Path, texts: Texts) -> None:
    tokens = CSharp(source).tokens
    for index in range(len(tokens) - 3):
        owner, dot, name, opening = tokens[index : index + 4]
        if (owner.kind, owner.text, dot.text) != (
            "name",
            "Loc",
            ".",
        ) or name.text not in CALLS:
            continue
        where = f"{file}:{name.line}: Loc.{name.text}"
        if opening.text != "(":
            texts.errors.append(
                f"{where} is not called directly, so its text cannot be collected."
            )
            continue
        call = arguments(tokens, index + 4)
        count = (
            2
            if name.text in ("N", "SourceN") or (name.text == "T" and len(call) > 1)
            else 1
        )
        values = [literal(argument) for argument in call[:count]]
        if len(values) < count or None in values:
            texts.errors.append(f"{where} needs a literal text.")
        elif name.text in ("N", "SourceN"):
            texts.add_plural(values[0], values[1], file, name.line)
        else:
            texts.add(values[0], file, *values[1:])


def extension(value: str, position: int) -> tuple[list[str], dict[str, str]]:
    """Read the arguments of a markup extension. The position is just after its name."""
    unnamed: list[str] = []
    named: dict[str, str] = {}
    name, part, quoted, was_quoted = "", "", False, False
    while position < len(value):
        character = value[position]
        position += 1
        if character == "\\" and position < len(value):
            part += value[position]
            position += 1
        elif character == "'":
            quoted, was_quoted = not quoted, True
        elif quoted:
            part += character
        elif character == "=" and not was_quoted:
            name, part = part.strip(), ""
        elif character in ",}":
            text = part if was_quoted else part.strip()
            if name:
                named[name] = text
            elif text:
                unnamed.append(text)
            name, part, was_quoted = "", "", False
            if character == "}":
                break
        elif not (was_quoted or not part and character.isspace()):
            part += character
    return unnamed, named


def collect_xaml(source: str, file: Path, texts: Texts) -> None:
    for element in ET.fromstring(source).iter():
        found: list[tuple[list[str], dict[str, str]]] = []
        if element.tag == XAML_ELEMENT:
            found.append(([], dict(element.attrib)))
        for value in element.attrib.values():
            found += [
                extension(value, m.end())
                for m in re.finditer(r"\{\s*loc:T(?=[\s}])", value)
            ]
        for unnamed, named in found:
            values = unnamed + [named[name] for name in ("Text",) if name in named]
            if len(values) != 1 or not values[0]:
                texts.errors.append(f"{file}: a loc:T needs one text, found {values}.")
            else:
                texts.add(values[0], file, named.get("Context"))


def collect(root: Path) -> Texts:
    texts = Texts()
    for path in sorted((root / "src").rglob("*")):
        file = path.relative_to(root)
        if path.suffix not in (".cs", ".xaml") or {"bin", "obj"} & set(file.parts):
            continue
        if ENGINE in file.parents or file == XAML_EXTENSION:
            continue
        source = path.read_text(encoding="utf-8-sig")
        if path.suffix == ".cs" and "Loc" in source:
            collect_csharp(source, file, texts)
        elif path.suffix == ".xaml" and "RevitModelMcp.Localization" in source:
            collect_xaml(source, file, texts)
    if (root / GOTCHAS).exists():
        for rule in json.loads((root / GOTCHAS).read_text(encoding="utf-8-sig")):
            texts.add(rule["message"], GOTCHAS)
    return texts


def dump(value: object) -> str:
    return json.dumps(value, ensure_ascii=False, indent=2) + "\n"


def generated(texts: Texts) -> dict[str, str]:
    """The generated files: the list of texts, and the English forms that the add-in embeds."""
    plurals = {many: [texts.singulars[many], many] for many in sorted(texts.plurals)}
    return {
        "source.json": dump(
            {
                "strings": {
                    text: sorted(texts.strings[text]) for text in sorted(texts.strings)
                },
                "plurals": {
                    text: sorted(texts.plurals[text]) for text in sorted(texts.plurals)
                },
            }
        ),
        "en.json": dump(
            {"language": "en", "name": "English", "strings": {}, "plurals": plurals}
        ),
    }


def text_errors(english: str, translation: object) -> Iterator[str]:
    if not isinstance(translation, str) or not translation.strip():
        yield "is empty"
        return
    if set(PLACEHOLDER.findall(translation)) != set(PLACEHOLDER.findall(english)):
        yield "has other placeholders than the English text"
    if stray_brace(translation) and not stray_brace(english):
        yield "has a single brace"


def stray_brace(text: str) -> bool:
    return bool(
        re.search("[{}]", PLACEHOLDER.sub("", text.replace("{{", "").replace("}}", "")))
    )


def check_language(path: Path, code: str, forms: int, texts: Texts) -> Iterator[str]:
    try:
        content = path.read_text(encoding="utf-8")
        data = json.loads(content)
    except (OSError, ValueError) as error:
        yield f"{path.name}: {error}"
        return
    if data.get("language") != code or not data.get("name"):
        yield f"{path.name}: the header needs language {code!r} and a name."
    for section, expected in (("strings", texts.strings), ("plurals", texts.plurals)):
        entries = data.get(section, {})
        for text in sorted(expected.keys() - entries.keys()):
            yield f"{path.name}: missing in {section}: {text!r}"
        for text in sorted(entries.keys() - expected.keys()):
            yield f"{path.name}: unknown in {section}: {text!r}"
    for text, translation in data.get("strings", {}).items():
        for error in text_errors(text, translation):
            yield f"{path.name}: {text!r} {error}."
    for text, translations in data.get("plurals", {}).items():
        if not isinstance(translations, list) or len(translations) != forms:
            yield f"{path.name}: {text!r} needs {forms} plural forms."
            continue
        for translation in translations:
            for error in text_errors(text, translation):
                yield f"{path.name}: {text!r} {error}."
    if content != dump(canonical(data)):
        yield f"{path.name}: sort the texts and use two spaces of indentation."


def canonical(data: dict) -> dict:
    sections = ("strings", "plurals")
    return data | {name: dict(sorted(data.get(name, {}).items())) for name in sections}


def check(root: Path, texts: Texts) -> list[str]:
    folder = root / ENGINE / "Languages"
    errors = []
    for name, content in generated(texts).items():
        path = folder / name
        if not path.is_file() or path.read_text(encoding="utf-8") != content:
            errors.append(f"{name} is stale; run python build/ui_strings.py --write.")
    for code, forms in LANGUAGES.items():
        errors += check_language(folder / f"{code}.json", code, forms, texts)
    return errors


def missing(root: Path, texts: Texts, code: str) -> dict[str, dict]:
    """The untranslated texts with the files that use them; a plural also shows its singular."""
    data = json.loads(
        (root / ENGINE / "Languages" / f"{code}.json").read_text(encoding="utf-8")
    )
    return {
        "strings": {
            text: sorted(texts.strings[text])
            for text in sorted(texts.strings.keys() - data["strings"].keys())
        },
        "plurals": {
            text: {"one": texts.singulars[text], "files": sorted(texts.plurals[text])}
            for text in sorted(texts.plurals.keys() - data["plurals"].keys())
        },
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=ROOT, help=argparse.SUPPRESS)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument(
        "--write", action="store_true", help="write source.json and en.json"
    )
    mode.add_argument(
        "--check", action="store_true", help="check the texts and every language"
    )
    mode.add_argument(
        "--missing", choices=LANGUAGES, help="print the untranslated texts as JSON"
    )
    options = parser.parse_args()
    texts = collect(options.root)
    errors = list(texts.errors)
    if options.check:
        errors += check(options.root, texts)
    elif not errors and options.write:
        for name, content in generated(texts).items():
            path = options.root / ENGINE / "Languages" / name
            path.write_text(content, encoding="utf-8", newline="\n")
    elif not errors:
        sys.stdout.reconfigure(encoding="utf-8")
        print(dump(missing(options.root, texts, options.missing)), end="")
    for error in errors:
        print(error, file=sys.stderr)
    return 1 if errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
