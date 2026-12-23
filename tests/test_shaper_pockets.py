from types import SimpleNamespace

import pytest

from inventor_mcp import pocketing, server


def test_replace_existing_false_refuses_before_shaper_cuts(monkeypatch):
    applied = []
    auto = SimpleNamespace(ApplyPockets=lambda i: applied.append(i) or '{"pockets": 1}')
    monkeypatch.setattr(server, "_shaper", lambda app: auto)
    monkeypatch.setattr(server, "resolve_document", lambda *a: SimpleNamespace(ComponentDefinition=None))
    monkeypatch.setattr(pocketing, "_existing_pocket_features", lambda cd: [SimpleNamespace(Name="Lightening Pockets")])
    monkeypatch.setitem(pocketing.PLANS, "p1", {"path": "x.ipt", "shaper": True})
    with pytest.raises(server.InventorError, match="replace_existing"):
        server.apply_lightening_pockets(None, "p1", replace_existing=False)
    assert applied == []
    assert server.apply_lightening_pockets(None, "p1") == {"pockets": 1}
