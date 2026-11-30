# Changelog

## 0.3.0 (2026-11-30)

First public release.

### Install options
- Claude Desktop extension (`.mcpb`) with a settings page: **Allow code execution** (off by default) and **Start Inventor if it isn't running**.
- Claude Code plugin with the same two options.
- ChatGPT desktop app / Codex plugin (local MCP server).
- Settings can also be set in `%LOCALAPPDATA%\inventor-mcp\settings.json`; `inventor_status` reports `scripting_enabled`.

### Security
- Autodesk's iLogic rule and event-trigger tools (`create_ilogic_rule`, `edit_ilogic_rule`, `run_ilogic_rule`, `edit_event_triggers`, `manage_external_rule_directories`) now sit behind the code-execution switch with the Python/iLogic script tools.
- Code tools share one circuit breaker: after a failed script or rule, the next call needs `acknowledge_error=true`.
- The HTTP transport is documented as local-only, with no authentication.

### Fixes
- Tools that add or delete things are no longer re-run when Inventor reports it's busy, which could apply a change twice (e.g. place a second copy of a part).
- `close_document` refuses to discard unsaved changes unless you pass `save=True` or `discard_changes=True`, and no longer hangs on a never-saved document.
- `set_parameters` and `set_features_suppressed` apply all changes or none.
- `remove_lightening_pockets` edits the part in a visible window.
- `run_inventor_script` no longer leaves a transaction open after `exit()`, and its description now says only the active document is rolled back.
- `capture_view` removes its temp files; reading the BOM no longer marks the assembly modified; image export restores the active document and detects files that weren't rewritten.
- Partial document names only match file names; old plans and jobs are cleaned up; cancelled calls stay tracked; a launch that never becomes ready reports an error.
