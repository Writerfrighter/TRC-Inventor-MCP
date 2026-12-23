"""Build the installable packages into dist/.

    python scripts/package.py            # all three
    python scripts/package.py plugin     # just one: plugin | chatgpt | mcpb

* inventor-mcp-<version>.plugin  Claude plugin (Claude Desktop / Cowork / Claude Code):
                                 .claude-plugin/plugin.json + skills + server source
* inventor-mcp-<version>-chatgpt.zip  ChatGPT desktop / Codex plugin: plugin.json + mcp.json
                                 + skills + server source (desktop only: local MCP server)
* inventor-mcp-<version>.mcpb    Claude Desktop extension (manifest.json + server source).
                                 CI builds this one with the official `mcpb pack` instead,
                                 which also validates it; this copy is for local testing.

All three run the server with `uv run`, so uv must be on the user's PATH.
"""

from __future__ import annotations

import json
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DIST = ROOT / "dist"

SERVER_FILES = ["src/mcpb_entry.py", "pyproject.toml", "uv.lock", "README.md", "LICENSE", "SECURITY.md", "CHANGELOG.md"]
SERVER_DIRS = ["src/inventor_mcp"]   # only the package: other folders under src/ are local work
SKIP_PARTS = {"__pycache__", ".venv", "backups", "dist", ".git", "shaper_addin"}


def _files(paths: list[str], dirs: list[str]) -> list[Path]:
    out = [ROOT / p for p in paths if (ROOT / p).is_file()]
    for d in dirs:
        for f in sorted((ROOT / d).rglob("*")):
            if f.is_file() and not (SKIP_PARTS & set(f.relative_to(ROOT).parts)) and f.suffix != ".pyc":
                out.append(f)
    return out


def _zip(target: Path, files: list[Path]) -> Path:
    DIST.mkdir(exist_ok=True)
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as z:
        for f in files:
            z.write(f, f.relative_to(ROOT).as_posix())
    return target


def version() -> str:
    return json.loads((ROOT / ".claude-plugin" / "plugin.json").read_text())["version"]


def check_versions() -> None:
    v = version()
    others = {
        "plugin.json": json.loads((ROOT / "plugin.json").read_text())["version"],
        "manifest.json": json.loads((ROOT / "manifest.json").read_text())["version"],
    }
    pyproject = (ROOT / "pyproject.toml").read_text()
    if f'version = "{v}"' not in pyproject:
        others["pyproject.toml"] = "differs"
    bad = {k: x for k, x in others.items() if x != v}
    if bad:
        raise SystemExit(f"Version mismatch with .claude-plugin/plugin.json ({v}): {bad}")


def build_plugin() -> Path:
    files = _files([".claude-plugin/plugin.json"] + SERVER_FILES, ["skills"] + SERVER_DIRS)
    return _zip(DIST / f"inventor-mcp-{version()}.plugin", files)


def build_chatgpt() -> Path:
    files = _files(["plugin.json", "mcp.json"] + SERVER_FILES, ["skills"] + SERVER_DIRS)
    return _zip(DIST / f"inventor-mcp-{version()}-chatgpt.zip", files)


def build_mcpb() -> Path:
    files = _files(["manifest.json"] + SERVER_FILES, SERVER_DIRS)
    return _zip(DIST / f"inventor-mcp-{version()}.mcpb", files)


BUILDERS = {"plugin": build_plugin, "chatgpt": build_chatgpt, "mcpb": build_mcpb}

if __name__ == "__main__":
    check_versions()
    wanted = sys.argv[1:] or list(BUILDERS)
    for name in wanted:
        path = BUILDERS[name]()
        with zipfile.ZipFile(path) as z:
            print(f"{path.relative_to(ROOT)}  ({len(z.namelist())} files, {path.stat().st_size // 1024} KB)")
