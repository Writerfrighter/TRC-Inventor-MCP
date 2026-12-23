"""`inventor-mcp install | uninstall | status`: the Shaper add-in, the MCP registrations, and old copies of both.

install   copies the bundled Shaper add-in into Inventor's ApplicationPlugins, registers this
          package's server with Claude Desktop and Claude Code (by absolute path, so nothing
          depends on PATH), copies the skills into Claude Code, offers to let Claude Code
          run the look-but-don't-change tools without asking, and offers to remove old
          registrations it finds: dev checkouts (`uv run --directory ...`, a repo's .venv),
          stale Shaper copies and .addin files. Things only the app can remove safely (a
          Claude Desktop extension, a Claude Code plugin) are listed with how to remove them.
uninstall removes what install added.
status    lists what's installed and what's old, changing nothing.

Paths come from APPDATA, LOCALAPPDATA and USERPROFILE, so a test can point them anywhere.
"""

from __future__ import annotations

import argparse
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path

NAME = "inventor"
PKG = Path(__file__).resolve().parent
ADDIN_SRC = PKG / "shaper_addin"
SKILLS_SRC = PKG / "skills"
OURS = re.compile(r"inventor[_-]mcp", re.I)
RUN = time.strftime("%Y%m%d%H%M%S")   # names this run's backups


def _appdata() -> Path:
    return Path(os.environ["APPDATA"])


def _local() -> Path:
    return Path(os.environ["LOCALAPPDATA"])


def _home() -> Path:
    return Path(os.environ.get("USERPROFILE") or Path.home())


def addin_dir() -> Path:
    return _appdata() / "Autodesk" / "ApplicationPlugins" / "Shaper"


def server_entry(env: dict | None = None) -> dict:
    return {"command": sys.executable, "args": ["-m", "inventor_mcp"], "env": env or {}}


def is_ours(entry: dict) -> bool:
    cmd = os.path.normcase(os.path.abspath(entry.get("command", "")))
    return cmd == os.path.normcase(sys.executable) and entry.get("args") == ["-m", "inventor_mcp"]


def mentions_us(name: str, entry: dict) -> bool:
    return bool(OURS.search(name) or OURS.search(json.dumps(entry)))   # the name "inventor" alone could be anyone's


# --------------------------------------------------------------------- where clients keep config
def desktop_configs(create: bool = False) -> list[Path]:
    """Claude Desktop config files: the current store app's Claude-Data folder, the older store
    app's LocalCache, and the classic %APPDATA%\\Claude. With create, a Claude Desktop that has
    a data folder but no config file yet gets one."""
    local = _local()
    dirs = [Path(p) for p in glob.glob(str(local / "Claude-Data" / "claude_*"))]
    dirs += [Path(p) for p in glob.glob(str(local / "Packages" / "Claude_*" / "LocalCache" / "Roaming" / "Claude"))]
    dirs.append(_appdata() / "Claude")
    files = [d / "claude_desktop_config.json" for d in dirs if (d / "claude_desktop_config.json").exists()]
    if create and not files:
        live = [d for d in dirs if d.exists() and not any(x.name.startswith(".user-data-left") for x in d.iterdir())]
        if live:
            files.append(live[0] / "claude_desktop_config.json")
    return files


def code_config() -> Path:
    return _home() / ".claude.json"


def read_json(p: Path) -> dict:
    try:
        return json.loads(p.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return {}


def write_json(p: Path, data: dict) -> None:
    if p.exists():
        backup = p.with_name(f"{p.name}.{RUN}.inventor-mcp.bak")
        if not backup.exists():   # one run writes a file several times: keep what was there before the first
            shutil.copy2(p, backup)
    p.parent.mkdir(parents=True, exist_ok=True)
    tmp = p.with_name(p.name + ".tmp")
    tmp.write_text(json.dumps(data, indent=2), encoding="utf-8")
    os.replace(tmp, p)


# --------------------------------------------------------------------- old copies
@dataclass
class Old:
    what: str                     # shown to the user
    fix: str = ""                 # how to remove it by hand, when install won't
    remove: callable = None       # removes it; None = report only
    dev: list[str] = field(default_factory=list)   # dev checkouts it pointed at (left in place)


def _dev_checkout(entry: dict) -> list[str]:
    """Source folders an old registration ran from (a repo's .venv, uv run --directory X)."""
    out = []
    text = [entry.get("command", "")] + [str(a) for a in entry.get("args", [])]
    for i, t in enumerate(text):
        cand = None
        if t == "--directory" and i + 1 < len(text):
            cand = Path(text[i + 1])
        elif re.search(r"[\\/]\.venv[\\/]", t):
            cand = Path(re.split(r"[\\/]\.venv[\\/]", t)[0])
        if cand and (cand / "pyproject.toml").exists() and "inventor-mcp" in (cand / "pyproject.toml").read_text(encoding="utf-8", errors="replace"):
            out.append(str(cand))
    return out


def _config_entries(path: Path, client: str) -> list[Old]:
    data = read_json(path)
    found = []
    scopes = [("", data.get("mcpServers") or {})]
    if client == "Claude Code":
        scopes += [(proj, v.get("mcpServers") or {}) for proj, v in (data.get("projects") or {}).items()]
    for proj, servers in scopes:
        for name, entry in list(servers.items()):
            if not isinstance(entry, dict) or not mentions_us(name, entry) or is_ours(entry):
                continue

            def drop(path=path, proj=proj, name=name):
                d = read_json(path)
                s = (d["projects"][proj] if proj else d)["mcpServers"]
                s.pop(name, None)
                write_json(path, d)

            where = f"{client} ({path})" + (f", project {proj}" if proj else "")
            found.append(Old(f"MCP server \"{name}\" in {where}: {entry.get('command')} {' '.join(map(str, entry.get('args', [])))}",
                             remove=drop, dev=_dev_checkout(entry)))
    return found


def find_old() -> list[Old]:
    old: list[Old] = []
    for cfg in desktop_configs():
        old += _config_entries(cfg, "Claude Desktop")
        for ext in glob.glob(str(cfg.parent / "Claude Extensions" / "*")):
            m = read_json(Path(ext) / "manifest.json")
            if m.get("name") == "inventor-mcp":
                old.append(Old(f"Claude Desktop extension {m.get('version', '')} ({ext})",
                               fix="Claude Desktop > Settings > Extensions > Autodesk Inventor > Uninstall"))
    if code_config().exists():
        old += _config_entries(code_config(), "Claude Code")
    plugins = read_json(_home() / ".claude" / "plugins" / "installed_plugins.json").get("plugins") or {}
    for key in plugins:
        if OURS.search(key) or key.split("@")[0] == NAME:
            old.append(Old(f"Claude Code plugin {key}", fix=f"claude plugin uninstall {key}"))

    plugins_dir = _appdata() / "Autodesk" / "ApplicationPlugins"
    for f in glob.glob(str(addin_dir() / "*.old*")) + glob.glob(str(addin_dir() / "*.blocked*")):
        old.append(Old(f"leftover Shaper file {f}", remove=lambda f=f: os.remove(f)))
    for d in glob.glob(str(plugins_dir / "*")):
        if Path(d) != addin_dir() and Path(d, "ShaperAddIn.dll").exists():
            old.append(Old(f"second Shaper copy {d}", remove=lambda d=d: shutil.rmtree(d)))
    addins = glob.glob(str(_appdata() / "Autodesk" / "Inventor 20*" / "Addins" / "*.addin"))
    addins += glob.glob(os.path.join(os.environ.get("ProgramData", r"C:\ProgramData"), "Autodesk", "Inventor 20*", "Addins", "*.addin"))
    for a in addins:
        try:
            text = Path(a).read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        if "ShaperAddIn" in text:
            old.append(Old(f"Shaper .addin registration {a}", remove=lambda a=a: os.remove(a)))

    here = os.path.normcase(str(Path(sys.executable).parent))
    receipt = Path(sys.prefix) / "uv-receipt.toml"   # `uv tool install` lists the launchers it made for this copy
    launchers = receipt.read_text(encoding="utf-8").lower() if receipt.exists() else ""
    for d in os.environ.get("PATH", "").split(os.pathsep):
        exe = Path(d) / "inventor-mcp.exe"
        if d and exe.exists() and os.path.normcase(str(Path(d))) != here and f'"{exe.as_posix().lower()}"' not in launchers:
            old.append(Old(f"another inventor-mcp on PATH: {exe}", fix="pip uninstall inventor-mcp (in that Python)"))
    return old


# --------------------------------------------------------------------- install / uninstall
def inventor_running() -> bool:
    out = subprocess.run(["tasklist", "/fi", "imagename eq Inventor.exe"], capture_output=True, text=True,
                         stdin=subprocess.DEVNULL,   # the server's stdin is the MCP pipe
                         creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)).stdout
    return "Inventor.exe" in out


def copy_addin() -> str:
    if not (ADDIN_SRC / "ShaperAddIn.dll").exists():
        return "this package has no Shaper add-in (a source install): skipped"
    dest = addin_dir()
    dest.mkdir(parents=True, exist_ok=True)
    for f in ADDIN_SRC.iterdir():
        target = dest / f.name
        if target.exists():
            try:
                target.unlink()
            except OSError:   # loaded by a running Inventor: move it aside, it goes next time
                target.rename(target.with_name(f"{target.name}.old{RUN}"))
        shutil.copy2(f, target)
    return f"Shaper add-in -> {dest}"


def old_env() -> dict[str, dict]:
    """Per config file, the env an old registration of ours set (code execution on, ...), to carry over."""
    out = {}
    for path in desktop_configs() + ([code_config()] if code_config().exists() else []):
        for name, entry in (read_json(path).get("mcpServers") or {}).items():
            if isinstance(entry, dict) and mentions_us(name, entry) and entry.get("env"):
                out.setdefault(str(path), dict(entry["env"]))
    return out


def register(scripting: bool | None, carry: dict[str, dict] | None = None) -> list[str]:
    done = []
    targets = [(p, "Claude Desktop") for p in desktop_configs(create=True)]
    if code_config().exists():
        targets.append((code_config(), "Claude Code"))
    for path, client in targets:
        data = read_json(path)
        servers = data.setdefault("mcpServers", {})
        if NAME in servers and not is_ours(servers[NAME]):   # someone else's, or an old one the user kept
            done.append(f"{client}: NOT registered, {path} already has another server named \"{NAME}\". "
                        "Remove or rename it, then run install again.")
            continue
        env = dict((servers.get(NAME) or {}).get("env") or (carry or {}).get(str(path)) or {})   # keep an old entry's settings
        if scripting is not None:
            env["INVENTOR_MCP_ENABLE_SCRIPTING"] = "1" if scripting else "0"
        if NAME not in servers or servers[NAME].get("env", {}) != env:
            servers[NAME] = server_entry(env)
            write_json(path, data)
        done.append(f"{client}: server \"{NAME}\" -> {sys.executable} -m inventor_mcp ({path})")
    if not targets:
        done.append("Claude Desktop and Claude Code not found: nothing registered")
    return done


def code_settings() -> Path:
    return _home() / ".claude" / "settings.json"


def allow_rules() -> list[str]:
    """Claude Code permission rules for the tools that only look."""
    from .server import READ_ONLY_TOOLS
    # capture_view only moves the camera. Planning pockets can briefly suppress the old ones and add a sketch.
    # Planning an auto-assembly can write new part files, some into the CAD library.
    tools = (READ_ONLY_TOOLS | {"capture_view"}) - {"plan_lightening_pockets", "plan_auto_assembly"}
    return [f"mcp__{NAME}__{t}" for t in sorted(tools)]


def missing_rules() -> list[str]:
    """Rules install can offer: only when the server Claude Code calls "inventor" is this one."""
    if not is_ours((read_json(code_config()).get("mcpServers") or {}).get(NAME) or {}):
        return []
    have = (read_json(code_settings()).get("permissions") or {}).get("allow") or []
    return [r for r in allow_rules() if r not in have]


def allow_tools(rules: list[str]) -> None:
    data = read_json(code_settings())
    data.setdefault("permissions", {}).setdefault("allow", []).extend(rules)
    write_json(code_settings(), data)


def disallow_tools() -> list[str]:
    data = read_json(code_settings())
    allow = (data.get("permissions") or {}).get("allow") or []
    keep = [r for r in allow if r not in allow_rules()]
    if keep == allow:
        return []
    data["permissions"]["allow"] = keep
    write_json(code_settings(), data)
    return [f"removed the read-only tool permissions from {code_settings()}"]


def _tree(d: Path) -> dict[str, bytes]:
    return {f.relative_to(d).as_posix(): f.read_bytes() for f in d.rglob("*") if f.is_file()}


def copy_skills() -> list[str]:
    if not SKILLS_SRC.exists() or not (_home() / ".claude").exists():
        return []
    out = []
    for s in SKILLS_SRC.iterdir():
        if (s / "SKILL.md").exists():
            dest = _home() / ".claude" / "skills" / s.name
            if dest.exists() and _tree(dest) != _tree(s):   # an older version or the user's own edits: can't tell, so keep it
                kept = _home() / ".claude" / "skills-replaced" / f"{s.name}-{RUN}"
                kept.parent.mkdir(parents=True, exist_ok=True)
                dest.rename(kept)
                out.append(f"the previous {s.name} skill was different: moved to {kept}")
            if not dest.exists():
                shutil.copytree(s, dest)
            out.append(f"Claude Code skill {s.name} -> {dest}")
    return out


def remove_skills() -> list[str]:
    out = []
    for s in SKILLS_SRC.iterdir() if SKILLS_SRC.exists() else []:
        dest = _home() / ".claude" / "skills" / s.name
        if not dest.exists():
            continue
        if _tree(dest) != _tree(s):
            out.append(f"left {dest} in place: it's not the copy this version installed")
            continue
        try:
            shutil.rmtree(dest)
            out.append(f"removed skill {dest}")
        except OSError as e:
            out.append(f"couldn't remove {dest} ({e})")
    return out


def unregister() -> list[str]:
    out = []
    for path in desktop_configs() + ([code_config()] if code_config().exists() else []):
        data = read_json(path)
        if is_ours((data.get("mcpServers") or {}).get(NAME) or {}):
            data["mcpServers"].pop(NAME)
            write_json(path, data)
            out.append(f"removed server \"{NAME}\" from {path}")
    return out


def _ask(question: str, yes: bool) -> bool:
    if yes:
        return True
    if not sys.stdin.isatty():
        print(question + " (not a terminal: no; pass --yes)")
        return False
    return input(question + " [Y/n] ").strip().lower() in ("", "y", "yes")


def _show_old(old: list[Old]) -> None:
    for o in old:
        print("  - " + o.what)
        if o.fix:
            print("      remove it yourself: " + o.fix)
    for d in sorted({d for o in old for d in o.dev}):
        print(f"  dev checkout {d} is left in place (it's your source folder; nothing runs from it after this)")


def cmd_status(_args) -> int:
    print(f"inventor-mcp {_version()} at {sys.executable}")
    dll = addin_dir() / "ShaperAddIn.dll"
    print(f"Shaper add-in: {'installed at ' + str(addin_dir()) if dll.exists() else 'not installed'}")
    for path in desktop_configs() + ([code_config()] if code_config().exists() else []):
        e = (read_json(path).get("mcpServers") or {}).get(NAME)
        state = "this install" if e and is_ours(e) else ("another copy" if e else "not registered")
        print(f"{path}: {state}")
    if rules := missing_rules():
        print(f"Claude Code still asks before {len(rules)} read-only tools: run install to allow them")
    old = find_old()
    print(f"old installs: {len(old) or 'none'}")
    _show_old(old)
    return 0


def cmd_install(args) -> int:
    if sys.platform != "win32":
        print("Inventor runs on Windows only.")
        return 1
    old = find_old()
    carry = old_env()   # before old entries go
    if old:
        print("Found old installs:")
        _show_old(old)
        removable = [o for o in old if o.remove]
        if removable and _ask(f"Remove the {len(removable)} that install can remove?", args.yes):
            for o in removable:
                try:
                    o.remove()
                except OSError as e:
                    print(f"  couldn't remove ({e}): {o.what}")
    print(copy_addin())
    for line in register(args.scripting, carry) + copy_skills():
        print(line)
    rules = missing_rules()
    if rules:
        print("These tools only look at your model (capture_view also moves the camera):")
        print("  " + ", ".join(r.removeprefix(f"mcp__{NAME}__") for r in rules))
        if _ask("Let Claude Code run them without asking each time?", args.yes):
            allow_tools(rules)
            print(f"allowed in {code_settings()}")
    print("Done. Restart Claude Desktop / Claude Code" + (" and Inventor." if inventor_running() else ".")
          + " The Shaper tab is in assemblies.")
    return 0


def cmd_uninstall(args) -> int:
    for line in disallow_tools() + unregister() + remove_skills():
        print(line)
    if addin_dir().exists() and _ask(f"Remove the Shaper add-in ({addin_dir()})?", args.yes):
        try:
            shutil.rmtree(addin_dir())
            print(f"removed {addin_dir()}")
        except OSError:
            print("Inventor has Shaper loaded: close Inventor and run uninstall again.")
    print("Then: uv tool uninstall inventor-mcp")
    return 0


def _version() -> str:
    from . import __version__
    return __version__


def main(argv: list[str]) -> int:
    ap = argparse.ArgumentParser(prog="inventor-mcp")
    sub = ap.add_subparsers(dest="cmd", required=True)
    i = sub.add_parser("install", help="install the Shaper add-in and register the server with Claude")
    i.add_argument("--yes", "-y", action="store_true", help="remove old installs and allow the read-only tools in Claude Code without asking")
    g = i.add_mutually_exclusive_group()
    g.add_argument("--scripting", dest="scripting", action="store_true", default=None,
                   help="turn on the tools that run Python and iLogic code")
    g.add_argument("--no-scripting", dest="scripting", action="store_false")
    u = sub.add_parser("uninstall", help="remove what install added")
    u.add_argument("--yes", "-y", action="store_true")
    sub.add_parser("status", help="show what's installed and any old installs")
    args = ap.parse_args(argv)
    return {"install": cmd_install, "uninstall": cmd_uninstall, "status": cmd_status}[args.cmd](args)
