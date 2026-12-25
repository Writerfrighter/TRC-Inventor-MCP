import json
from types import SimpleNamespace

import pytest

from inventor_mcp import installer, server

PLAN = {"plan_id": "p1", "assembly": "Gearbox.iam", "lines": [
    {"index": 1, "kind": "bearing", "title": "Bearing", "used_by_default": True, "parts": 1, "error": None},
    {"index": 2, "kind": "bolt", "title": "Bolt", "used_by_default": False, "parts": 0, "error": "No screw is long enough"}]}


def inventor(auto, activated=True):
    """An Inventor whose Shaper add-in has this automation object."""
    addin = SimpleNamespace(Activated=activated, Automation=auto)
    return SimpleNamespace(ApplicationAddIns=SimpleNamespace(ItemById=lambda i: addin))


def shaper(applied, answer='{"inserted": [{"index": 1, "what": "Bearing"}]}'):
    return SimpleNamespace(Version="1.0", PlanAuto=lambda: json.dumps(PLAN),
                           ApplyAuto=lambda plan_id, lines: applied.append((plan_id, lines)) or answer)


def test_plan_inserts_nothing():
    applied = []
    assert server.plan_auto_assembly(inventor(shaper(applied))) == PLAN
    assert applied == []


def test_plan_when_late_binding_reads_the_method_as_a_property():
    auto = SimpleNamespace(Version="1.0", PlanAuto=json.dumps(PLAN))
    assert server.plan_auto_assembly(inventor(auto)) == PLAN


def test_plan_with_standoffs_uses_its_own_entry_point():
    auto = SimpleNamespace(Version="1.0", PlanAuto="{}", PlanAutoStandoffs=json.dumps(PLAN))
    assert server.plan_auto_assembly(inventor(auto), tapped_standoffs=True) == PLAN
    with pytest.raises(server.InventorError, match="older build"):
        server.plan_auto_assembly(inventor(SimpleNamespace(Version="1.0", PlanAuto="{}")), tapped_standoffs=True)


def test_apply_all_some_or_no_lines():
    applied = []
    app = inventor(shaper(applied))
    assert server.apply_auto_assembly(app, "p1")["inserted"] == [{"index": 1, "what": "Bearing"}]
    server.apply_auto_assembly(app, "p1", lines=[1, 3])
    server.apply_auto_assembly(app, "p1", lines=[])   # must not turn into "all of them"
    assert applied == [("p1", "null"), ("p1", "[1, 3]"), ("p1", "[]")]


def test_error_from_shaper_is_shown():
    app = inventor(shaper([], '{"error": "The assembly changed since this plan was made. Plan again."}'))
    with pytest.raises(server.InventorError, match="Plan again"):
        server.apply_auto_assembly(app, "p1")


@pytest.mark.parametrize("app, says", [
    (SimpleNamespace(ApplicationAddIns=None), "needs the Shaper add-in"),                  # not installed
    (inventor(shaper([]), activated=False), "needs the Shaper add-in"),
    (inventor(SimpleNamespace(Version="1.0", PlanPockets=None)), "older build"),
])
def test_shaper_missing_or_older(app, says):
    for call in (lambda: server.plan_auto_assembly(app), lambda: server.apply_auto_assembly(app, "p1"), lambda: server.search_parts(app, "neo"),
                 lambda: server.insert_part(app), lambda: server.size_drive(app, 18, 36), lambda: server.check_hardware(app)):
        with pytest.raises(server.InventorError, match=says) as e:
            call()
        assert "inventor-mcp install" in str(e.value)


def part_tools(calls, answer="{}"):
    def record(name):
        return lambda *args: calls.append((name, *args)) or answer
    return SimpleNamespace(Version="1.0", SearchParts=record("search"), InsertPart=record("insert"),
                           SizeDrive=record("size"), CheckHardware=record("check"))


def test_part_tools_pass_on_what_was_asked():
    calls = []
    app = inventor(part_tools(calls))
    server.search_parts(app, "hex bearing", kind=" Bearing ", limit=5000)
    server.size_drive(app, 18, 36)
    server.size_drive(app, 18, 36, 100, "#25")
    server.check_hardware(app)
    assert calls == [("search", "hex bearing", "bearing", 100), ("size", 0.0, 18, 36, ""), ("size", 100.0, 18, 36, "#25"), ("check",)]


def test_insert_part_uses_the_named_holes_or_the_selection(monkeypatch):
    calls = []
    app = inventor(part_tools(calls, '{"inserted": "M4 x 16 mm"}'))
    app.ActiveEditDocument = SimpleNamespace(DocumentType=server.K_ASSEMBLY, ComponentDefinition="asm")
    monkeypatch.setattr(server.joints, "locate", lambda app, find, cd, occ, near, pick, tol: (f"{occ} {near} {pick}", occ))
    monkeypatch.setattr(server.joints, "proxy", lambda occ, entity: entity)
    monkeypatch.setattr(server.joints, "describe", lambda e: {"hole": e})
    hole = {"occurrence": "Plate:1", "near_mm": [1, 2, 3]}
    r = server.insert_part(app, [hole], "bolt", options={"Length": "16 mm"})
    edge = "Plate:1 [1, 2, 3] circle"
    assert r == {"inserted": "M4 x 16 mm", "holes": [{"hole": edge}]}
    assert calls[0][:3] == ("insert", edge, None)
    assert json.loads(calls[0][3]) == {"kind": "bolt", "part": None, "options": {"Length": "16 mm"}}
    assert server.insert_part(app) == {"inserted": "M4 x 16 mm"} and calls[1][1:3] == (None, None)
    for bad in ([], [hole] * 3, [{"occurrence": "Plate:1"}]):
        with pytest.raises(server.InventorError):
            server.insert_part(app, bad)
    assert len(calls) == 2


def test_find_occurrence_with_a_slash_in_its_name(monkeypatch):
    def occ(name, *subs):
        return SimpleNamespace(Name=name, SubOccurrences=subs)
    monkeypatch.setattr(server, "items", list)
    bolt, plate = occ("Screw 10 - 24 x 1/2:1"), occ("Plate:1")
    asm = SimpleNamespace(Occurrences=[occ("Screw 10 - 24 x 1"), bolt, occ("Gearbox:1", plate, bolt)])
    assert server.find_occurrence(asm, "screw 10 - 24 x 1/2:1") is bolt   # as insert_part names it
    assert server.find_occurrence(asm, "Gearbox:1/Screw 10 - 24 x 1/2:1") is bolt
    assert server.find_occurrence(asm, "Gearbox:1\\plate:1") is plate
    for path, says in (("Gearbox:1/Nope:1", "'Nope:1' under Gearbox:1"), ("Gearbox:12", "'Gearbox:12' under the top level"), ("/", "Empty")):
        with pytest.raises(server.InventorError, match=says):
            server.find_occurrence(asm, path)


def test_auto_assembly_is_not_read_only_or_pre_allowed():
    # planning can write part files into the CAD library
    assert not {"plan_auto_assembly", "apply_auto_assembly", "insert_part", "plan_lightening_pockets"} & server.READ_ONLY_TOOLS
    assert not [r for r in installer.allow_rules() if "auto_assembly" in r]


def test_find_document_refuses_two_open_files_with_one_name(monkeypatch):
    def doc(path):
        return SimpleNamespace(FullFileName=path, DisplayName=path.rsplit("\\", 1)[-1])
    a, b, hidden = doc(r"C:\bot\shooter\Side Plate.ipt"), doc(r"C:\bot\intake\Side Plate.ipt"), doc(r"C:\bot\Base.ipt")
    app = SimpleNamespace(Documents=SimpleNamespace(VisibleDocuments=[a, b]))
    monkeypatch.setattr(server, "items", lambda c: c if isinstance(c, list) else [a, b, hidden])
    with pytest.raises(server.InventorError, match="matches several"):
        server.find_document(app, "Side Plate.ipt")
    assert server.find_document(app, r"C:\bot\intake\Side Plate.ipt") is b
    assert server.find_document(app, "base") is hidden
