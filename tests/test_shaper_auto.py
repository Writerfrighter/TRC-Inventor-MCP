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
    for call in (lambda: server.plan_auto_assembly(app), lambda: server.apply_auto_assembly(app, "p1")):
        with pytest.raises(server.InventorError, match=says) as e:
            call()
        assert "inventor-mcp install" in str(e.value)


def test_only_planning_is_read_only_and_neither_is_pre_allowed():
    assert "plan_auto_assembly" in server.READ_ONLY_TOOLS
    assert "apply_auto_assembly" not in server.READ_ONLY_TOOLS
    assert not [r for r in installer.allow_rules() if "auto_assembly" in r]
