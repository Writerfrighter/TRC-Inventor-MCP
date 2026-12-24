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


def test_uvs_own_launcher_is_not_an_old_install(profile, monkeypatch, tmp_path):
    ours, other = tmp_path / "bin" / "inventor-mcp.exe", tmp_path / "Python" / "inventor-mcp.exe"
    for exe in (ours, other):
        exe.parent.mkdir()
        exe.touch()
    (tmp_path / "uv-receipt.toml").write_text(f'entrypoints = [{{ name = "inventor-mcp", install-path = "{ours.as_posix()}" }}]')
    monkeypatch.setattr(sys, "prefix", str(tmp_path))
    monkeypatch.setenv("PATH", os.pathsep.join([str(ours.parent), str(other.parent)]))
    assert [o.what for o in installer.find_old() if "on PATH" in o.what] == [f"another inventor-mcp on PATH: {other}"]


def test_uninstall_removes_only_ours(profile):
    installer.main(["install", "--yes"])
    installer.main(["uninstall", "--yes"])
    assert servers(profile.desk) == {"other": {"command": "x"}}
    assert "inventor" not in servers(profile.code)


def settings(profile):
    return profile.code.parent / ".claude" / "settings.json"


def test_backup_is_the_file_before_the_run(profile):
    before = profile.code.read_text()
    installer.main(["install", "--yes"])
    backups = list(profile.code.parent.glob(".claude.json.*.inventor-mcp.bak"))
    assert [b.read_text() for b in backups] == [before]


def test_someone_elses_inventor_server_is_left_alone(profile):
    theirs = {"command": "node", "args": ["cad-server.js"]}
    profile.code.write_text(json.dumps({"mcpServers": {"inventor": theirs}}))
    installer.main(["install", "--yes"])
    installer.main(["uninstall", "--yes"])
    assert servers(profile.code) == {"inventor": theirs}
    assert not settings(profile).exists()   # rules named mcp__inventor__* would allow their tools


def test_answering_no_keeps_the_old_registration(profile, monkeypatch):
    before = servers(profile.desk)
    monkeypatch.setattr(installer, "_ask", lambda *_: False)
    installer.main(["install"])
    assert servers(profile.desk) == before
    assert not settings(profile).exists()


def test_read_only_tools_are_allowed_and_nothing_else(profile):
    settings(profile).parent.mkdir()
    settings(profile).write_text(json.dumps({"model": "x", "permissions": {"allow": ["Bash(ls)"], "deny": ["Read(x)"]}}))
    installer.main(["install", "--yes"])
    installer.main(["install", "--yes"])   # adds nothing twice
    p = json.loads(settings(profile).read_text())["permissions"]
    # spelled out on purpose: a tool newly marked read_only must be looked at before it skips the prompt
    assert p["allow"] == ["Bash(ls)"] + ["mcp__inventor__" + t for t in (
        "capture_view", "check_hardware", "check_interference", "describe_sketch", "find_geometry", "get_assembly_tree",
        "get_bill_of_materials", "get_document_info", "get_iproperties", "get_physical_properties", "get_selection",
        "inventor_status", "job_result", "list_constraints", "list_documents", "list_features", "list_parameters", "measure",
        "search_parts", "size_drive")]
    installer.main(["uninstall", "--yes"])
    assert json.loads(settings(profile).read_text()) == {"model": "x", "permissions": {"allow": ["Bash(ls)"], "deny": ["Read(x)"]}}


def test_skills_keep_user_edits_and_uninstall(profile, monkeypatch, tmp_path):
    src = tmp_path / "skills"
    (src / "inventor-modeling").mkdir(parents=True)
    (src / "inventor-modeling" / "SKILL.md").write_text("ours")
    monkeypatch.setattr(installer, "SKILLS_SRC", src)
    claude = profile.code.parent / ".claude"
    dest = claude / "skills" / "inventor-modeling"
    dest.mkdir(parents=True)
    (dest / "mine.md").write_text("mine")
    installer.main(["install", "--yes"])
    assert [f.name for f in dest.iterdir()] == ["SKILL.md"]
    assert [f.read_text() for f in (claude / "skills-replaced").rglob("mine.md")] == ["mine"]
    installer.main(["uninstall", "--yes"])
    assert not dest.exists()
