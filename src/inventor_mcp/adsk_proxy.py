"""Re-export tools from Autodesk's official Inventor MCP server (Inventor 2027.2+).

Inventor 2027.2 ships a local stdio MCP server, ``InvMcpStdio.exe /Inventor``, that
exposes the Autodesk Assistant's tools (iLogic, Model States, iParts, Vault-aware
placement, PDF/image export, ...). At startup this module launches it as a child
process, lists its tools and registers them on our server, so a client sees one
server with both tool sets.

* Shared: Autodesk's server allows ONE agent per Inventor instance, so we never hold
  it. Each forwarded call starts InvMcpStdio.exe, makes the call and exits (~1-2 s
  overhead). That way several copies of this server (Claude Desktop, Claude Code, ...)
  can all use it; if another copy is mid-call we wait and retry.
* Cached tool list: the tool list is saved under %LOCALAPPDATA%\\inventor-mcp, so
  the tools are still listed when the link is busy at startup.
* Retried: if they can't be listed at startup (Inventor isn't running yet), a background
  task tries again once it is, and tells the client its tool list changed.
* Optional: if the exe isn't found (older Inventor, Inventor LT/RO) or doesn't answer,
  the server starts with its own tools only.
* Serialized: every forwarded call first takes the COM thread (see
  ``InventorBridge.exclusive``), so Autodesk's calls and ours never hit Inventor at
  the same time.
* Same long-call handling as our tools: past the call budget the client gets a
  job_id for job_result instead of a dropped call.
* SDK 2.x only (uses MCPServer's Tool model); on 1.x this is a no-op.

Environment:
  INVENTOR_MCP_ADSK=0            turn the proxy off
  INVENTOR_MCP_ADSK_EXE=path     use this InvMcpStdio.exe instead of searching
  INVENTOR_MCP_ADSK_SKIP=a,b     extra Autodesk tool names to hide
  INVENTOR_MCP_ADSK_TIMEOUT=600  seconds before a forwarded call is abandoned
  INVENTOR_MCP_ADSK_ENCODING=cp1252  override the text encoding used to talk to it
"""

import asyncio
import glob
import json
import locale
import os
import sys
import tempfile
import weakref
from contextlib import asynccontextmanager, suppress
from typing import Any, Callable

import anyio

from ._env import env_flag
from .installer import inventor_running

# Autodesk tools that duplicate one of ours; ours stay (mm units, '/' occurrence paths).
DUPLICATES = {
    "save_document",
    "place_component",
    "set_component_state",
    "get_document_info",
    "open_file",
    "close_documents",
    "get_all_open_documents",
    "get_document_selections",
    "get_document_parameters",
    "create_user_parameter",
    "edit_parameter",
    "update_document",
}
# Tools that run or store arbitrary code; exposed only with INVENTOR_MCP_ENABLE_SCRIPTING=1,
# like run_inventor_script. iLogic rules are VB.NET, and event triggers save code into the
# file so it runs for whoever opens it next.
SCRIPTING = {
    "execute_python_script",
    "execute_ilogic_code",
    "create_ilogic_rule",
    "edit_ilogic_rule",
    "run_ilogic_rule",
    "edit_event_triggers",
    "manage_external_rule_directories",
}
# Tools that execute code now: they share run_inventor_script's circuit breaker.
BREAKER_TOOLS = {"execute_python_script", "execute_ilogic_code", "run_ilogic_rule"}
# Set when a code tool fails; the next code tool call must pass acknowledge_error=true.
SCRIPT_BREAKER: dict[str, Any] = {}
ACK_SCHEMA = {
    "type": "boolean",
    "description": "Set true to run even though the previous script/rule failed. Check "
    "document state with a read-only call and tell the user first.",
}

DESCRIPTION_PREFIX = (
    "[Autodesk official tool: uses Inventor's document units and full file paths, "
    "not this server's mm convention] "
)

# Shown by inventor_status.
STATUS: dict[str, Any] = {"enabled": False, "exe": None, "tools": [], "error": None}

RETRY_S = 15.0       # how often to look for Inventor when the tools couldn't be listed at startup
RETRY_MAX_S = 300.0  # doubles up to this while Inventor runs but its MCP server doesn't answer
_CONNECTIONS: Any = weakref.WeakSet()   # clients to tell when the tool list changes


def find_exe() -> str | None:
    override = os.environ.get("INVENTOR_MCP_ADSK_EXE")
    if override:
        return override if os.path.isfile(override) else None
    base = os.environ.get("ProgramFiles", r"C:\Program Files")
    hits = glob.glob(os.path.join(base, "Autodesk", "Inventor 20*", "Bin", "AutodeskAssistant", "InvMcpStdio.exe"))
    return sorted(hits)[-1] if hits else None  # newest Inventor year


def _skip_set(scripting_enabled: bool) -> set[str]:
    skip = set(DUPLICATES)
    if not scripting_enabled:
        skip |= SCRIPTING
    extra = os.environ.get("INVENTOR_MCP_ADSK_SKIP", "")
    skip |= {s.strip() for s in extra.split(",") if s.strip()}
    return skip



BUSY_MARKER = "Another agent is already connected"


class AdskBusy(RuntimeError):
    pass


def _params(exe: str):
    from mcp import StdioServerParameters

    return StdioServerParameters(
        command=exe,
        args=["/Inventor"],
        env=dict(os.environ),
        cwd=os.path.dirname(exe),
        # InvMcpStdio.exe (31.20) writes the Windows ANSI code page (cp1252: '\x95'
        # bullets, '\x97' dashes), not the UTF-8 MCP requires.
        encoding=os.environ.get("INVENTOR_MCP_ADSK_ENCODING") or locale.getencoding(),
        encoding_error_handler="replace",
    )


async def _session_call(exe: str, work: Callable[[Any], Any]) -> Any:
    """Start InvMcpStdio.exe, run ``await work(session)``, shut it down again."""
    from mcp import ClientSession, stdio_client

    timeout = float(os.environ.get("INVENTOR_MCP_ADSK_CONNECT_TIMEOUT", "30"))
    errlog = tempfile.TemporaryFile(mode="w+", encoding="utf-8", errors="replace")
    try:
        try:
            async with stdio_client(_params(exe), errlog=errlog) as (read, write):
                async with ClientSession(read, write) as session:
                    with anyio.fail_after(timeout):
                        await session.initialize()
                    return await work(session)
        except BaseException as exc:
            if isinstance(exc, (KeyboardInterrupt, SystemExit, asyncio.CancelledError)):
                raise
            errlog.seek(0)
            err = errlog.read().strip()
            if BUSY_MARKER in err:
                raise AdskBusy(err) from None
            raise RuntimeError(err or repr(exc)) from None
    finally:
        errlog.close()


async def _with_retry(exe: str, work: Callable[[Any], Any], attempts: int = 8) -> Any:
    """Retry while another agent (e.g. another copy of this server) holds Autodesk's slot."""
    for i in range(attempts):
        try:
            return await _session_call(exe, work)
        except AdskBusy:
            if i == attempts - 1:
                raise
            await asyncio.sleep(min(0.5 * (i + 1), 3.0))


def _cache_path(exe: str) -> str:
    base = os.path.join(os.environ.get("LOCALAPPDATA", tempfile.gettempdir()), "inventor-mcp")
    stamp = int(os.path.getmtime(exe))
    return os.path.join(base, f"adsk-tools-{stamp}.json")


async def _load_tool_list(exe: str) -> tuple[list[Any], str]:
    from mcp_types import Tool as WireTool

    async def work(session):
        return (await session.list_tools()).tools

    cache = _cache_path(exe)
    try:
        tools = await _with_retry(exe, work, attempts=4)
        os.makedirs(os.path.dirname(cache), exist_ok=True)
        with open(cache, "w", encoding="utf-8") as f:
            json.dump([t.model_dump(mode="json", by_alias=True, exclude_none=True) for t in tools], f)
        return tools, "live"
    except Exception as exc:
        if os.path.isfile(cache):
            with open(cache, encoding="utf-8") as f:
                return [WireTool.model_validate(t) for t in json.load(f)], f"cache ({exc})"
        raise


def watch_clients(server: Any) -> None:
    """Advertise that the tool list can change, and remember who to tell. SDK 2.x only; call before serving."""
    from mcp.server.lowlevel.server import NotificationOptions

    low = server._lowlevel_server
    options = low.create_initialization_options
    low.create_initialization_options = lambda: options(NotificationOptions(tools_changed=True))

    async def remember(ctx, call_next):
        if ctx.method == "initialize":
            _CONNECTIONS.add(ctx.session._connection)
        return await call_next(ctx)

    server.middleware.append(remember)


async def _announce(server: Any) -> None:
    from mcp.shared.subscriptions import ToolsListChanged

    await server._subscriptions.publish(ToolsListChanged())   # clients on the 2026-07-28 protocol
    for c in list(_CONNECTIONS):                              # older ones
        await c.send_tool_list_changed()


async def _keep_trying(server: Any, load: Callable[[], Any]) -> None:
    delay = RETRY_S
    while True:
        await asyncio.sleep(delay)
        try:
            if not await asyncio.to_thread(inventor_running):
                delay = RETRY_S
                continue
            await load()
        except Exception as exc:
            _failed(exc)
            delay = min(delay * 2, RETRY_MAX_S)
            continue
        await _announce(server)
        return


def _failed(exc: Exception) -> None:
    STATUS["error"] = (f"could not list Autodesk's Inventor MCP tools: {exc} "
                       "(trying again in the background while Inventor is running)")


@asynccontextmanager
async def mounted(
    server: Any,
    bridge: Any,
    await_with_budget: Callable[..., Any],
    budget: float,
    scripting_enabled: bool,
    sdk2: bool,
):
    """Lifespan helper: register Autodesk's tools (nothing stays connected)."""
    retry = None
    if sdk2 and env_flag("INVENTOR_MCP_ADSK", True):
        exe = find_exe()
        STATUS["exe"] = exe
        if exe is None:
            STATUS["error"] = "InvMcpStdio.exe not found (needs Inventor 2027.2 Professional or newer)"
        else:
            async def load():
                listed, source = await _load_tool_list(exe)
                _register(server, exe, listed, bridge, await_with_budget, budget, scripting_enabled)
                STATUS["source"] = source

            try:
                await load()
            except Exception as exc:
                _failed(exc)
                print(f"inventor-mcp: {STATUS['error']}", file=sys.stderr)
                retry = asyncio.create_task(_keep_trying(server, load))
    try:
        yield
    finally:
        if retry:
            retry.cancel()
            with suppress(asyncio.CancelledError):
                await retry


def _register(server, exe, listed, bridge, await_with_budget, budget, scripting_enabled):
    from mcp.server.mcpserver.exceptions import ToolError
    from mcp.server.mcpserver.tools import Tool

    call_timeout = float(os.environ.get("INVENTOR_MCP_ADSK_TIMEOUT", "600"))
    skip = _skip_set(scripting_enabled)
    manager = server._tool_manager

    class ProxyTool(Tool):
        async def run(self, arguments, context, convert_result=False):
            result = await self.fn(arguments)
            return self.fn_metadata.convert_result(result) if convert_result else result

    def _placeholder():  # gives us a no-output-schema FuncMetadata to reuse
        return None

    meta = Tool.from_function(_placeholder, name="adsk_placeholder", structured_output=False).fn_metadata

    def make_forwarder(name: str):
        async def call(arguments: dict[str, Any]):
            async def work(session):
                return await session.call_tool(name, arguments, read_timeout_seconds=call_timeout)

            async with bridge.exclusive():
                try:
                    res = await _with_retry(exe, work)
                except AdskBusy:
                    raise ToolError(
                        "Autodesk's Inventor MCP server is in use by another agent (it allows one "
                        "at a time, e.g. the Autodesk Assistant panel or another MCP client). "
                        "Try again in a moment."
                    ) from None
                except RuntimeError as exc:
                    raise ToolError(f"Autodesk's Inventor MCP server failed: {exc}") from None
            if res.is_error:
                text = " ".join(getattr(c, "text", "") for c in res.content).strip()
                if name in BREAKER_TOOLS:
                    SCRIPT_BREAKER["error"] = text or f"{name} failed"
                raise ToolError(text or f"Autodesk tool {name} failed")
            return res

        async def forward(arguments: dict[str, Any]):
            arguments = dict(arguments or {})
            if name in BREAKER_TOOLS:
                ack = bool(arguments.pop("acknowledge_error", False))
                if SCRIPT_BREAKER and not ack:
                    raise ToolError(
                        "Refused: the previous script/rule failed. Re-read the error, check "
                        "document state, and tell the user before modifying again. Pass "
                        "acknowledge_error=true to run anyway. Previous error: "
                        + SCRIPT_BREAKER.get("error", "")[-1500:]
                    )
                SCRIPT_BREAKER.clear()
            fut = asyncio.ensure_future(call(arguments))
            return await await_with_budget(fut, name, budget)

        return forward

    added = []
    for t in listed:
        if t.name in skip or manager.get_tool(t.name) is not None:
            continue
        params = t.input_schema
        if t.name in BREAKER_TOOLS:
            params = json.loads(json.dumps(params or {"type": "object"}))
            params.setdefault("properties", {})["acknowledge_error"] = ACK_SCHEMA
        manager._tools[t.name] = ProxyTool(
            fn=make_forwarder(t.name),
            name=t.name,
            title=t.title,
            description=DESCRIPTION_PREFIX + (t.description or ""),
            parameters=params,
            fn_metadata=meta,
            is_async=True,
            annotations=t.annotations,
        )
        added.append(t.name)
    STATUS.update(enabled=True, tools=sorted(added), error=None)
