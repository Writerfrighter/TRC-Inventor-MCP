"""Autodesk's tools show up, and clients hear about it, when Inventor starts after the server."""
import asyncio

import pytest

pytest.importorskip("mcp.server.mcpserver")   # the proxy needs SDK 2.x
from mcp import Client
from mcp.server.mcpserver import MCPServer
from mcp_types import Tool

from inventor_mcp import adsk_proxy


def make_server(monkeypatch, load):
    monkeypatch.setattr(adsk_proxy, "RETRY_S", 0.02)
    monkeypatch.setattr(adsk_proxy, "find_exe", lambda: "fake.exe")
    monkeypatch.setattr(adsk_proxy, "_load_tool_list", load)
    monkeypatch.setattr(adsk_proxy, "STATUS", {"enabled": False, "exe": None, "tools": [], "error": None})
    monkeypatch.delenv("INVENTOR_MCP_ADSK", raising=False)
    server = MCPServer("t", lifespan=lambda s: adsk_proxy.mounted(s, None, None, 45, True, True))
    adsk_proxy.watch_clients(server)
    return server


def test_tools_appear_once_inventor_runs(monkeypatch):
    running = False
    calls = []

    async def load(exe):
        calls.append(running)
        if not running or len(calls) < 3:   # still fails once while Inventor is starting up
            raise RuntimeError("No running Inventor instance was found.")
        return [Tool(name="create_ilogic_rule", input_schema={"type": "object"})], "live"

    async def scenario():
        nonlocal running
        server = make_server(monkeypatch, load)
        monkeypatch.setattr(adsk_proxy, "inventor_running", lambda: running)
        told = asyncio.Event()

        async def on_message(m):
            if "ToolListChanged" in type(m).__name__ or "tools/list_changed" in str(getattr(m, "method", "")):
                told.set()

        async with Client(server, mode="legacy", message_handler=on_message) as c:
            assert (await c.list_tools()).tools == []
            await asyncio.sleep(0.2)
            assert calls == [False]   # Autodesk's exe isn't started while Inventor is closed
            assert "trying again" in adsk_proxy.STATUS["error"]
            running = True
            await asyncio.wait_for(told.wait(), 5)
            assert [t.name for t in (await c.list_tools()).tools] == ["create_ilogic_rule"]
            assert adsk_proxy.STATUS["error"] is None

    asyncio.run(scenario())


def test_server_stops_while_still_waiting(monkeypatch):
    async def load(exe):
        raise RuntimeError("nope")

    async def scenario():
        monkeypatch.setattr(adsk_proxy, "inventor_running", lambda: False)
        async with Client(make_server(monkeypatch, load), mode="legacy"):
            pass
        await asyncio.sleep(0.05)
        assert len(asyncio.all_tasks()) == 1

    asyncio.run(asyncio.wait_for(scenario(), 10))
