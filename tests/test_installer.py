import json
import os
import sys
from types import SimpleNamespace

import pytest

from inventor_mcp import installer


@pytest.fixture
def profile(tmp_path, monkeypatch):
    for var, sub in (("APPDATA", "Roaming"), ("LOCALAPPDATA", "Local"), ("USERPROFILE", "home")):
        (tmp_path / sub).mkdir()
        monkeypatch.setenv(var, str(tmp_path / sub))
    monkeypatch.setenv("PATH", os.path.join(os.environ.get("SystemRoot", r"C:\Windows"), "System32"))   # no inventor-mcp.exe from the test's own venv
    desk = tmp_path / "Local" / "Claude-Data" / "claude_abc" / "claude_desktop_config.json"
    desk.parent.mkdir(parents=True)
    desk.write_text(json.dumps({"preferences": {"x": 1}, "mcpServers": {
        "inventor": {"command": r"C:\dev\inventor-mcp\.venv\Scripts\python.exe", "args": ["-m", "inventor_mcp"],
                     "env": {"INVENTOR_MCP_ENABLE_SCRIPTING": "1"}},
        "other": {"command": "x"}}}))
    code = tmp_path / "home" / ".claude.json"
    code.write_text(json.dumps({"mcpServers": {"inventor-mcp": {"command": "uv", "args": ["run", "--directory", r"C:\dev", "inventor-mcp"]}},
                                "projects": {"C:/p": {"mcpServers": {"inv": {"command": "uv", "args": ["run", "inventor-mcp"]}}}}}))
    return SimpleNamespace(desk=desk, code=code)


def servers(p):
    return json.loads(p.read_text())["mcpServers"]


def test_install_replaces_old_registrations_and_keeps_settings(profile):
    assert installer.main(["install", "--yes"]) == 0
    d = servers(profile.desk)
    assert d["inventor"]["command"] == sys.executable and d["inventor"]["env"] == {"INVENTOR_MCP_ENABLE_SCRIPTING": "1"}
    assert d["other"] == {"command": "x"}
    assert json.loads(profile.desk.read_text())["preferences"] == {"x": 1}
    c = json.loads(profile.code.read_text())
    assert list(c["mcpServers"]) == ["inventor"] and c["projects"]["C:/p"]["mcpServers"] == {}
    assert installer.find_old() == []


def test_uninstall_removes_only_ours(profile):
    installer.main(["install", "--yes"])
    installer.main(["uninstall", "--yes"])
    assert servers(profile.desk) == {"other": {"command": "x"}}
    assert "inventor" not in servers(profile.code)
