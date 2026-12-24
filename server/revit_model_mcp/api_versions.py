"""Answers from the Revit API version index that build/ApiVersionIndex generates."""

from __future__ import annotations

import gzip
import re
from collections import Counter
from collections.abc import Iterator
from dataclasses import dataclass, field
from functools import lru_cache
from importlib.resources import files
from typing import Any

FIRST_YEAR = 2022
LAST_YEAR = 2027
YEARS = range(FIRST_YEAR, LAST_YEAR + 1)
STATUS_NAMES = {"+": "supported", "o": "obsolete", "-": "missing"}
# Changes that break existing code come first.
CHANGE_ORDER = ("removed", "signatureChanged", "obsoleted", "added", "noLongerObsolete")
# Parameter types in C# spelling, as the documentation IDs in the index name them.
KEYWORDS = {
    "bool": "System.Boolean",
    "byte": "System.Byte",
    "char": "System.Char",
    "double": "System.Double",
    "float": "System.Single",
    "int": "System.Int32",
    "long": "System.Int64",
    "object": "System.Object",
    "short": "System.Int16",
    "string": "System.String",
    "uint": "System.UInt32",
    "ulong": "System.UInt64",
}


@dataclass(frozen=True)
class Entry:
    """One line of the index. A member with an empty status exists whenever its type does."""

    status: str = ""
    hint: str = ""
    extra: str = ""


@dataclass
class ApiType:
    entry: Entry
    members: dict[str, Entry] = field(default_factory=dict)

    @property
    def bases(self) -> list[str]:
        return self.entry.extra.split(";") if self.entry.extra else []


@dataclass(frozen=True)
class Query:
    kind: str
    path: str
    arity: int | None
    parameters: list[str] | None
    returns: list[str] | None


@lru_cache(maxsize=1)
def _index() -> tuple[dict[str, str], dict[str, ApiType]]:
    packed = files("revit_model_mcp").joinpath("data", "revit_api_versions.txt.gz").read_bytes()
    packages: dict[str, str] = {}
    types: dict[str, ApiType] = {}
    current = ApiType(Entry())
    for line in gzip.decompress(packed).decode("utf-8").splitlines():
        key, *columns = line.split("\t")
        if key == "package":
            packages[columns[0]] = columns[1]
        elif key.startswith("T:"):
            current = types[key[2:]] = ApiType(Entry(*columns))
        elif key != "schema":
            current.members[key] = Entry(*columns)
    return packages, types


def lookup(
    query: str | None, from_year: int | None, to_year: int | None, limit: int, offset: int
) -> dict[str, Any]:
    if (from_year is None) != (to_year is None):
        raise ValueError("Give both from_year and to_year, or neither.")
    if from_year is not None and to_year is not None:
        if from_year not in YEARS or to_year not in YEARS:
            raise ValueError(f"Years must be from {FIRST_YEAR} to {LAST_YEAR}.")
        if from_year >= to_year:
            raise ValueError("from_year must be earlier than to_year.")
    elif query is None:
        raise ValueError("Give a query, or from_year and to_year.")
    packages, types = _index()
    parsed = None if query is None else _parse(query, types)
    found = [] if parsed is None else _resolve(parsed, types)
    result: dict[str, Any] = {"status": "found"}
    if from_year is None or to_year is None:
        assert parsed is not None
        if not found:
            result["status"] = "unknown"
            if parsed.kind in ("", "T") and _is_namespace(parsed, types):
                raise ValueError("This is a namespace. Give a type or member, or add both years.")
            if overloads := _resolve(Query(parsed.kind, parsed.path, None, None, None), types):
                result["otherOverloads"] = [_symbol(*item[:2]) for item in overloads[:20]]
        items = [_describe(types, *item) for item in found]
    else:
        items = list(_changes(types, from_year - FIRST_YEAR, to_year - FIRST_YEAR))
        if parsed is not None:
            declared = {_symbol(owner, member) for _, member, owner in found}
            # A member follows its type, so the change of the type is the answer for it too.
            for type_name, member, owner in found:
                entry = types[owner].members[member] if member else None
                status = _effective(types[type_name].entry, types[owner].entry, entry)
                if status[from_year - FIRST_YEAR] != "-" or status[to_year - FIRST_YEAR] != "-":
                    declared |= {f"T:{type_name}", f"T:{owner}"}
            named = parsed.parameters is None and parsed.arity is None and parsed.returns is None
            if not declared and not (named and _is_known(parsed, types)):
                result["status"] = "unknown"
            items = [
                item
                for item in items
                if item["symbol"] in declared or (named and _within(item["symbol"], parsed))
            ]
        items.sort(key=lambda item: (CHANGE_ORDER.index(item["change"]), item["symbol"][2:]))
        counts = Counter(item["change"] for item in items)
        result["counts"] = {change: counts[change] for change in CHANGE_ORDER}
    end = offset + limit
    return {
        **result,
        "total": len(items),
        "items": items[offset:end],
        "nextOffset": end if end < len(items) else None,
        "compilation": "not_checked",
        "runtime": "not_checked",
        "referencePackages": packages,
    }


def _parse(query: str, types: dict[str, ApiType]) -> Query:
    text, constructor = re.subn(r"^\s*new\s", "", query)
    text = re.sub(r"\b(?:ref|out|in)\s+([^,)]+)", r"\1@", text)
    text = "".join(text.split())
    kind = ""
    if match := re.match(r"([TPMFE]):", text):
        kind, text = match[1], text[2:]
    # A conversion operator ends with ~ReturnType, the only part that tells its overloads apart.
    text, _, returned = text.partition("~")
    name, bracket, rest = text.partition("(")
    parameters = _tokens(rest.rpartition(")")[0] or rest.rstrip(")")) if bracket else None
    if bracket and not parameters:
        # A bare Name() is how people write a method, so it means every overload.
        parameters = None
    arity = None
    if match := re.search(r"``(\d+)$", name):
        arity, name = int(match[1]), name[: match.start()]
    elif match := re.search(r"<([^<>]*)>$", name):
        arity, name = match[1].count(",") + 1, name[: match.start()]
    name = name.replace("+", ".").replace("..ctor", ".#ctor").strip(".")
    if not name:
        raise ValueError("query must name a Revit API type or member.")
    head, _, last = name.rpartition(".")
    if constructor:
        # Always a constructor, so an unknown type never falls back to a member of that name.
        name = f"{name.removesuffix('.#ctor')}.#ctor"
    elif head and last == head.rpartition(".")[2]:
        name = f"{head}.#ctor"
    elif bracket and _types_named(name, types):
        name += ".#ctor"
    return Query(kind, name, arity, parameters, _tokens(returned) or None)


def _tokens(parameters: str) -> list[str]:
    """Split a parameter list into type names and punctuation, whatever its spelling."""
    text = parameters.replace("<", "{").replace(">", "}")
    text = re.sub(r"([\w.]+)\?", r"System.Nullable{\1}", text)
    return [KEYWORDS.get(token, token) for token in re.findall(r"[\w.`]+|[^\w.`]", text)]


def _same_types(written: str, wanted: list[str]) -> bool:
    actual = _tokens(written)
    return len(actual) == len(wanted) and all(
        have == want or have.endswith("." + want) for have, want in zip(actual, wanted, strict=True)
    )


def _resolve(query: Query, types: dict[str, ApiType]) -> list[tuple[str, str, str]]:
    """Return (type, member key, declaring type) for every match. A type has an empty member key."""
    signature = (query.arity, query.parameters, query.returns)
    if query.kind in ("", "T") and signature == (None, None, None):
        if named := _types_named(query.path, types):
            return [(name, "", name) for name in named]
    if query.kind == "T":
        return []
    owner, _, name = query.path.rpartition(".")
    owners = _types_named(owner, types) if owner else list(types)
    for wanted in (name, re.sub(r"^(?:get|set)_", "", name)):
        found = [
            (type_name, member, declaring)
            for type_name in owners
            for member, declaring in (
                _members(type_name, types)
                if owner
                else ((m, type_name) for m in types[type_name].members)
            )
            if _member_name(member) == wanted
            and query.kind in ("", member[0])
            and (query.arity is None or f"``{query.arity}" in member.partition("(")[0])
            and (
                query.parameters is None
                or _same_types(member.partition("(")[2].rpartition(")")[0], query.parameters)
            )
            and (query.returns is None or _same_types(member.partition("~")[2], query.returns))
        ]
        if found:
            return found
    return []


def _types_named(name: str, types: dict[str, ApiType]) -> list[str]:
    return [name] if name in types else [key for key in types if key.endswith("." + name)]


def _members(type_name: str, types: dict[str, ApiType]) -> Iterator[tuple[str, str]]:
    """List own and inherited members once each, nearest declaration first, with the declaring type."""
    seen: set[str] = set()
    pending = [type_name]
    while pending:
        current = pending.pop(0)
        for member in types[current].members:
            # Constructors are never inherited.
            if member not in seen and (current == type_name or not member.startswith("M:#")):
                seen.add(member)
                yield member, current
        pending.extend(types[current].bases)


def _member_name(member: str) -> str:
    return re.split(r"[(`~]", member[2:], maxsplit=1)[0]


def _symbol(type_name: str, member: str) -> str:
    return f"{member[:2]}{type_name}.{member[2:]}" if member else f"T:{type_name}"


def _within(symbol: str, query: Query) -> bool:
    """Tell whether a symbol is the named namespace, type or member, or lies inside it."""
    return query.kind in ("", symbol[0]) and _contains(re.split(r"[(`]", symbol[2:])[0], query.path)


def _contains(name: str, path: str) -> bool:
    return f".{path}." in f".{name}."


def _is_known(query: Query, types: dict[str, ApiType]) -> bool:
    return any(_contains(name, query.path) for name in types) or any(
        _within(_symbol(name, member), query)
        for name, item in types.items()
        for member in item.members
    )


def _is_namespace(query: Query, types: dict[str, ApiType]) -> bool:
    return not _types_named(query.path, types) and any(
        _contains(name, query.path) for name in types
    )


def _effective(owner: Entry, declaring: Entry, member: Entry | None) -> str:
    own = (
        "+" * len(YEARS) if member is None else member.status or declaring.status.replace("o", "+")
    )
    return "".join(
        "-" if "-" in pair else "o" if "o" in pair else "+"
        for pair in zip(owner.status, own, strict=True)
    )


def _describe(
    types: dict[str, ApiType], type_name: str, member: str, declaring: str
) -> dict[str, Any]:
    owner = types[type_name].entry
    entry = types[declaring].members[member] if member else None
    status = _effective(owner, types[declaring].entry, entry)
    present = status.rstrip("-")
    supported = present.rstrip("o")
    first = len(status) - len(status.lstrip("-"))
    row: dict[str, Any] = {
        "symbol": _symbol(type_name, member),
        "metadata": {
            str(year): STATUS_NAMES[code] for year, code in zip(YEARS, status, strict=True)
        },
        "introduced": FIRST_YEAR + first if present and first else None,
        "obsoleteSince": FIRST_YEAR + len(supported) if len(supported) < len(present) else None,
        "removedIn": FIRST_YEAR + len(present) if len(present) < len(status) else None,
        "replacementHint": (entry.hint if entry else "") or owner.hint or None,
    }
    if declaring != type_name:
        row["declaredBy"] = declaring
    if entry and entry.extra:
        row["signatureChanges"] = [
            {"year": int(change[:4]), "signature": change[5:]} for change in entry.extra.split("|")
        ]
    return row


def _signature(entry: Entry, position: int) -> str:
    current = ""
    for change in entry.extra.split("|"):
        if change and int(change[:4]) <= FIRST_YEAR + position:
            current = change[5:]
    return current


def _change(before: str, after: str) -> str | None:
    if before == after:
        return None
    if before == "-":
        return "added"
    if after == "-":
        return "removed"
    return "obsoleted" if after == "o" else "noLongerObsolete"


def _changes(types: dict[str, ApiType], start: int, end: int) -> Iterator[dict[str, Any]]:
    """List differences between two years. Members of an added or removed type are only counted."""
    for name, item in types.items():
        change = _change(item.entry.status[start], item.entry.status[end])
        if change:
            row: dict[str, Any] = {"symbol": f"T:{name}", "change": change}
            if change in ("added", "removed"):
                year = end if change == "added" else start
                row["members"] = sum(
                    not entry.status or entry.status[year] != "-" for entry in item.members.values()
                )
            if item.entry.hint and change in ("removed", "obsoleted"):
                row["replacementHint"] = item.entry.hint
            yield row
        if "-" in (item.entry.status[start], item.entry.status[end]):
            continue
        for member, entry in item.members.items():
            if entry.status and (own := _change(entry.status[start], entry.status[end])):
                row = {"symbol": _symbol(name, member), "change": own}
                if entry.hint and own in ("removed", "obsoleted"):
                    row["replacementHint"] = entry.hint
                yield row
            if (not entry.status or "-" not in (entry.status[start], entry.status[end])) and (
                old := _signature(entry, start)
            ) != (new := _signature(entry, end)):
                yield {
                    "symbol": _symbol(name, member),
                    "change": "signatureChanged",
                    "from": old,
                    "to": new,
                }
