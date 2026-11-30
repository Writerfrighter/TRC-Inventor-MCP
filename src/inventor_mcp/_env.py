"""On/off settings.

Each flag is read from, in order:
  1. the environment variable (e.g. INVENTOR_MCP_ENABLE_SCRIPTING), which is how
     Claude Desktop's extension settings and Claude Code's plugin options arrive;
  2. %LOCALAPPDATA%\\inventor-mcp\\settings.json, key = variable name without the
     INVENTOR_MCP_ prefix, lower-case (e.g. {"enable_scripting": true}). This is the
     way to change a setting for clients with no settings UI, such as the ChatGPT /
     Codex plugin;
  3. the built-in default.

Values accept 1/true/yes/on and 0/false/no/off in any case. An empty value counts as
unset, so a blank plugin option falls through to settings.json.
"""

import json
import os
import tempfile
from typing import Any

_TRUE = {"1", "true", "yes", "on"}
_FALSE = {"0", "false", "no", "off"}
PREFIX = "INVENTOR_MCP_"


def settings_path() -> str:
    base = os.environ.get("LOCALAPPDATA") or tempfile.gettempdir()
    return os.path.join(base, "inventor-mcp", "settings.json")


def _settings() -> dict[str, Any]:
    try:
        with open(settings_path(), encoding="utf-8") as f:
            data = json.load(f)
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def _parse(value: Any) -> "bool | None":
    if isinstance(value, bool):
        return value
    if value is None:
        return None
    v = str(value).strip().lower()
    if v in _TRUE:
        return True
    if v in _FALSE:
        return False
    return None


def env_flag(name: str, default: bool) -> bool:
    parsed = _parse(os.environ.get(name))
    if parsed is not None:
        return parsed
    key = name[len(PREFIX):].lower() if name.startswith(PREFIX) else name.lower()
    parsed = _parse(_settings().get(key))
    return default if parsed is None else parsed
