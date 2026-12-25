import asyncio
from unittest.mock import patch

import pytest
from mcp.server.mcpserver.exceptions import ToolError

import revit_model_mcp.server as revit_server

SHORT = {"supported": "+", "obsolete": "o", "missing": "-"}


class NoRevit:
    async def execute(self, *_args, **_kwargs):
        raise AssertionError("The tool must not contact Revit.")


def call(**arguments):
    with patch.object(revit_server, "channel", NoRevit()):
        return asyncio.run(
            revit_server.mcp.call_tool("revit_api_versions", arguments)
        ).structured_content


def years(item):
    assert list(item["metadata"]) == ["2022", "2023", "2024", "2025", "2026", "2027"]
    return "".join(SHORT[status] for status in item["metadata"].values())


@pytest.mark.parametrize(
    ("query", "symbol", "expected"),
    [
        ("ElementId.IntegerValue", "P:Autodesk.Revit.DB.ElementId.IntegerValue", "++oo--"),
        ("P:Autodesk.Revit.DB.ElementId.Value", "P:Autodesk.Revit.DB.ElementId.Value", "--++++"),
        ("DisplayUnitType", "T:Autodesk.Revit.DB.DisplayUnitType", "------"),
        ("BuiltInParameterGroup", "T:Autodesk.Revit.DB.BuiltInParameterGroup", "++o---"),
        ("new ElementId(int)", "M:Autodesk.Revit.DB.ElementId.#ctor(System.Int32)", "++oo--"),
        ("ElementId.#ctor(long)", "M:Autodesk.Revit.DB.ElementId.#ctor(System.Int64)", "--++++"),
        (
            "Curve.Intersect(Curve, CurveIntersectResultOption)",
            "M:Autodesk.Revit.DB.Curve.Intersect(Autodesk.Revit.DB.Curve,"
            "Autodesk.Revit.DB.CurveIntersectResultOption)",
            "----++",
        ),
        (
            "Curve.Intersect(Curve, out IntersectionResultArray)",
            "M:Autodesk.Revit.DB.Curve.Intersect(Autodesk.Revit.DB.Curve,"
            "Autodesk.Revit.DB.IntersectionResultArray@)",
            "++++o-",
        ),
        (
            "Entity.Get<T>(string)",
            "M:Autodesk.Revit.DB.ExtensibleStorage.Entity.Get``1(System.String)",
            "++++++",
        ),
        ("SpecTypeId.String", "T:Autodesk.Revit.DB.SpecTypeId.String", "++++++"),
        (
            "Element.get_Parameter(Guid)",
            "P:Autodesk.Revit.DB.Element.Parameter(System.Guid)",
            "++++++",
        ),
    ],
)
def test_query_reports_every_year(query, symbol, expected):
    result = call(query=query)
    assert result["status"] == "found"
    assert [(item["symbol"], years(item)) for item in result["items"]] == [(symbol, expected)]


def test_query_summarizes_the_lifecycle_and_leaves_other_levels_unchecked():
    result = call(query="ElementId.IntegerValue")
    item = result["items"][0]
    assert (item["introduced"], item["obsoleteSince"], item["removedIn"]) == (None, 2024, 2026)
    assert "ElementId.Value" in item["replacementHint"]
    assert (result["compilation"], result["runtime"]) == ("not_checked", "not_checked")
    assert set(result["referencePackages"]) == {str(year) for year in range(2022, 2028)}
    added = call(query="ElementId.Value")["items"][0]
    assert (added["introduced"], added["obsoleteSince"], added["removedIn"]) == (2024, None, None)


def test_inherited_member_names_its_declaring_type():
    item = call(query="Wall.Name")["items"][0]
    assert item["symbol"] == "P:Autodesk.Revit.DB.Wall.Name"
    assert item["declaredBy"] == "Autodesk.Revit.DB.Element"


@pytest.mark.parametrize("query", ["ElementId.Valeu", "elementid", "Zyxwvut", "T:ElementId.Value"])
def test_unknown_name_is_never_supported(query):
    result = call(query=query)
    assert (result["status"], result["total"], result["items"]) == ("unknown", 0, [])


def test_unknown_overload_lists_the_known_ones():
    result = call(query="ElementId(string)")
    assert result["status"] == "unknown"
    assert result["items"] == []
    assert "M:Autodesk.Revit.DB.ElementId.#ctor(System.Int64)" in result["otherOverloads"]


def test_year_pair_lists_changes_for_one_type():
    result = call(query="Autodesk.Revit.DB.ElementId", from_year=2023, to_year=2026)
    changes = {item["symbol"]: item["change"] for item in result["items"]}
    assert changes["P:Autodesk.Revit.DB.ElementId.IntegerValue"] == "removed"
    assert changes["M:Autodesk.Revit.DB.ElementId.#ctor(System.Int32)"] == "removed"
    assert changes["P:Autodesk.Revit.DB.ElementId.Value"] == "added"
    assert all(".ElementId." in symbol for symbol in changes)
    assert result["counts"]["removed"] == 2


def test_year_pair_reports_signature_changes_and_obsolete_members():
    result = call(query="Electrical.WireType.Insulation", from_year=2025, to_year=2026)
    assert [
        (item["change"], item["from"].split()[0], item["to"].split()[0]) for item in result["items"]
    ] == [
        (
            "signatureChanged",
            "Autodesk.Revit.DB.Electrical.InsulationType",
            "Autodesk.Revit.DB.ElementId",
        )
    ]
    obsolete = call(query="ElementId.IntegerValue", from_year=2022, to_year=2024)
    assert [item["change"] for item in obsolete["items"]] == ["obsoleted"]


def test_removed_type_counts_its_members_instead_of_listing_them():
    result = call(query="BuiltInParameterGroup", from_year=2024, to_year=2025)
    assert [item["symbol"] for item in result["items"]] == [
        "T:Autodesk.Revit.DB.BuiltInParameterGroup"
    ]
    assert result["items"][0]["change"] == "removed"
    assert result["items"][0]["members"] > 50


@pytest.mark.parametrize(
    ("query", "start", "end", "change"),
    [
        ("BuiltInParameterGroup.PG_DATA", 2024, 2025, "removed"),
        ("BuiltInParameterGroup.PG_DATA", 2023, 2024, "obsoleted"),
        ("CurveIntersectResultOption.Simple", 2025, 2026, "added"),
    ],
)
def test_member_diff_includes_the_change_of_its_type(query, start, end, change):
    result = call(query=query, from_year=start, to_year=end)
    type_name = f"T:Autodesk.Revit.DB.{query.partition('.')[0]}"
    assert [(item["symbol"], item["change"]) for item in result["items"]] == [(type_name, change)]


def test_empty_brackets_ask_for_a_constructor():
    assert call(query="new Wall()")["status"] == "unknown"
    symbols = [item["symbol"] for item in call(query="new ElementId()")["items"]]
    assert symbols
    assert all(".ElementId.#ctor" in symbol for symbol in symbols)


@pytest.mark.parametrize("query", ["new ElementId.Value()", "new ElementId.Value", "new Value()"])
def test_new_never_falls_back_to_a_member(query):
    result = call(query=query)
    assert (result["status"], result["items"]) == ("unknown", [])


@pytest.mark.parametrize("years", [{}, {"from_year": 2022, "to_year": 2027}])
@pytest.mark.parametrize(
    ("returned", "status"),
    [("", "found"), ("~Autodesk.Revit.DB.XYZ", "found"), ("~XYZ", "found")]
    + [("~Autodesk.Revit.DB.ElementId", "unknown")],
)
def test_conversion_operator_is_matched_by_its_return_type(returned, status, years):
    cloud = "Autodesk.Revit.DB.PointClouds.CloudPoint"
    assert call(query=f"M:{cloud}.op_Implicit({cloud}){returned}", **years)["status"] == status


def test_known_name_without_changes_differs_from_an_unknown_name():
    same = call(query="Wall.Name", from_year=2022, to_year=2027)
    assert (same["status"], same["total"]) == ("found", 0)
    assert call(query="Wall.Naem", from_year=2022, to_year=2027)["status"] == "unknown"


def test_pages_cover_the_full_diff_once():
    first = call(from_year=2025, to_year=2026, limit=100)
    symbols, offset = [], 0
    while offset is not None:
        page = call(from_year=2025, to_year=2026, limit=100, offset=offset)
        symbols += [(item["symbol"], item["change"]) for item in page["items"]]
        offset = page["nextOffset"]
    assert len(symbols) == len(set(symbols)) == first["total"] == sum(first["counts"].values())
    assert first["items"][0]["change"] == "removed"


@pytest.mark.parametrize(
    "arguments",
    [
        {},
        {"from_year": 2024},
        {"to_year": 2024},
        {"from_year": 2021, "to_year": 2024},
        {"from_year": 2024, "to_year": 2028},
        {"from_year": 2026, "to_year": 2024},
        {"from_year": 2024, "to_year": 2024},
        {"query": ""},
        {"query": "()"},
        {"query": "Autodesk.Revit.DB"},
        {"query": "Wall", "limit": 0},
        {"query": "Wall", "offset": -1},
    ],
)
def test_invalid_arguments_are_refused(arguments):
    with pytest.raises(ToolError):
        call(**arguments)
