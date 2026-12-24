"""Connection to Autodesk Inventor over COM.

All COM traffic happens on ONE dedicated thread. COM objects are apartment-bound,
and MCP servers receive calls from an asyncio loop, so every tool submits its work
to this thread and awaits the result.

Objects are late-bound (win32com.client.dynamic) on purpose: early-bound makepy
wrappers type everything by its *declared* return type (e.g. ``Document``), which
hides members like ``ComponentDefinition`` and breaks when the gen_py cache goes
stale between Inventor versions.
"""

from __future__ import annotations

import asyncio
import contextlib
import functools
import os
import re
import subprocess
import threading
import time
import winreg
from concurrent.futures import ThreadPoolExecutor
from typing import Any, Callable

import pythoncom
import win32com.client
import win32gui
import win32process
from win32com.client import dynamic, gencache

from ._env import env_flag

def _late_dispatch(dispatch, userName=None, resultCLSID=None, typeinfo=None, clsctx=None):
    return dynamic.Dispatch(dispatch, userName)


def keep_results_late_bound() -> None:
    """Stop late-bound objects from turning early-bound once a gen_py cache exists.

    pywin32 compiles the stub for a late-bound *method* call (e.g. Documents.Item)
    with ``Dispatch = win32com.client.Dispatch``, which returns a makepy class whenever
    the Inventor typelib has been cached (any EnsureDispatch/early_bound call creates
    that cache, and it persists in %TEMP%\\gen_py). Those classes are typed by the
    *declared* return type, so a part comes back as a bare ``Document`` without
    ``ComponentDefinition``. Property gets aren't affected, which is why it looks random.
    """
    if getattr(dynamic.CDispatch._make_method_, "_late_bound_patch", False):
        return
    original = dynamic.CDispatch._make_method_

    def _make_method_(self, name):
        real = win32com.client.Dispatch
        win32com.client.Dispatch = _late_dispatch   # read once, when the stub is built
        try:
            return original(self, name)
        finally:
            win32com.client.Dispatch = real

    _make_method_._late_bound_patch = True
    dynamic.CDispatch._make_method_ = _make_method_


keep_results_late_bound()


# Inventor is busy (modal dialog, recompute) -> these come back; retrying usually works.
_RETRYABLE = {
    -2147418111,  # RPC_E_CALL_REJECTED
    -2147417846,  # RPC_E_SERVERCALL_RETRYLATER
}


class InventorError(RuntimeError):
    """An error worth showing to the model verbatim."""


def describe_com_error(exc: pythoncom.com_error) -> str:
    hresult, msg, excepinfo, _ = (list(exc.args) + [None] * 4)[:4]
    detail = ""
    if excepinfo and len(excepinfo) > 2 and excepinfo[2]:
        detail = f": {excepinfo[2]}"
    return f"Inventor COM error {hresult} ({msg}){detail}"


class InventorBridge:
    def __init__(self) -> None:
        self._pool = ThreadPoolExecutor(
            max_workers=1,
            thread_name_prefix="inventor-com",
            initializer=pythoncom.CoInitialize,
        )
        self._app: Any = None
        self._hwnd = 0
        self._pid = 0
        self._left_open: dict[int, list[str]] = {}   # process id: unsaved documents, for Inventors whose window was closed
        self.launch_if_missing = env_flag("INVENTOR_MCP_LAUNCH", True)

    # --- runs on the COM thread -------------------------------------------------
    @staticmethod
    def _active() -> Any:
        """The Inventor registered with Windows, or None. One whose window was closed isn't registered."""
        try:
            raw = pythoncom.GetActiveObject("Inventor.Application")
        except pythoncom.com_error:
            return None
        return dynamic.Dispatch(raw.QueryInterface(pythoncom.IID_IDispatch))

    @staticmethod
    def _start() -> None:
        """Open Inventor as if from the Start menu.

        One started through COM never exits when its window is closed, and a child process
        could be killed along with this server. Explorer starts it as neither.
        """
        try:
            clsid = winreg.QueryValue(winreg.HKEY_CLASSES_ROOT, r"Inventor.Application\CLSID")
            command = winreg.QueryValue(winreg.HKEY_CLASSES_ROOT, rf"CLSID\{clsid}\LocalServer32")
            exe = re.match(r'"?(.+?\.exe)', command, re.I)[1]
        except (OSError, TypeError):
            raise InventorError("Autodesk Inventor doesn't seem to be installed on this PC.") from None
        subprocess.Popen(["explorer.exe", exe], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    def close_leftover(self) -> None:
        """Quit the Inventor we're connected to if the user closed its window.

        Our connection keeps the process running with no window, and letting go of the
        connection doesn't end it. One with unsaved documents is left running and reported.
        """
        app = self._app
        # no COM call while the window is there: Inventor may be busy or hung
        if app is None or not self._hwnd or win32gui.IsWindowVisible(self._hwnd):
            return
        try:
            if app.Visible:
                return
            active = self._active()
            if active is not None and active.MainFrameHWND == self._hwnd:
                return   # hidden on purpose by some other program
            docs = app.Documents
            unsaved = [d.DisplayName for d in (docs.Item(i) for i in range(1, docs.Count + 1)) if d.Dirty]
            if unsaved:
                self._left_open[self._pid] = unsaved
            else:
                app.Quit()
        except pythoncom.com_error as exc:
            if exc.args and exc.args[0] in _RETRYABLE:
                return   # busy: look again later
        except AttributeError:
            pass   # already gone
        self._app = None

    def left_open(self) -> list[str]:
        """Unsaved documents in Inventors still running with no window."""
        running = win32process.EnumProcesses()
        self._left_open = {pid: docs for pid, docs in self._left_open.items() if pid in running}
        return [name for docs in self._left_open.values() for name in docs]

    def app(self, launch: bool = True) -> Any:
        """The Inventor to work in. With launch=False, None when it isn't running."""
        self.close_leftover()
        if self._app is not None:
            try:
                _ = self._app.Caption  # cheap liveness probe
                return self._app
            # pywin32's late binding reports a dead server (Inventor restarted) as AttributeError
            except (pythoncom.com_error, AttributeError):
                self._app = None
        app = self._active()
        if app is None:
            if not launch:
                return None
            if not self.launch_if_missing:
                raise InventorError(
                    "Autodesk Inventor is not running. Start Inventor and try again."
                )
            self._start()
            # Inventor needs a moment after launch before it accepts API calls.
            for _ in range(240):
                time.sleep(0.5)
                try:
                    app = self._active()
                    if app is not None and app.Ready:
                        break
                except (pythoncom.com_error, AttributeError):
                    pass
            else:
                raise InventorError(
                    "Inventor was launched but did not become ready within 2 minutes. "
                    "Try again once it has finished starting."
                )
        self._hwnd = app.MainFrameHWND   # fails if Inventor is busy; without it we'd never notice the window closing
        self._pid = win32process.GetWindowThreadProcessId(self._hwnd)[1]
        self._app = app
        return app

    def _run(self, fn: Callable[..., Any], kwargs: dict[str, Any], retry_whole: bool, launch: bool = True) -> Any:
        attempts = 10
        # Getting the app is read-only, so it is always safe to retry.
        for attempt in range(attempts):
            try:
                app = self.app(launch)
                break
            except pythoncom.com_error as exc:
                if exc.args and exc.args[0] in _RETRYABLE and attempt < attempts - 1:
                    time.sleep(0.3 * (attempt + 1))
                    continue
                raise InventorError(describe_com_error(exc)) from exc
        # Re-running the whole tool is only safe for tools that are read-only or idempotent:
        # a "busy" rejection halfway through a modifying tool would otherwise apply its
        # first steps twice (e.g. place_component placing a second copy).
        for attempt in range(attempts if retry_whole else 1):
            try:
                return fn(app, **kwargs)
            except pythoncom.com_error as exc:
                busy = bool(exc.args) and exc.args[0] in _RETRYABLE
                if busy and retry_whole and attempt < attempts - 1:
                    time.sleep(0.3 * (attempt + 1))
                    continue
                msg = describe_com_error(exc)
                if busy and not retry_whole:
                    msg += (
                        ". Inventor was busy (a dialog is open or it is still recomputing). "
                        "This tool changes the model, so it was not retried automatically: part "
                        "of the change may already be applied. Check the document state first."
                    )
                raise InventorError(msg) from exc

    # --- called from asyncio ------------------------------------------------------
    async def call(self, fn: Callable[..., Any], /, *, _retry_whole: bool = True, _launch: bool = True, **kwargs: Any) -> Any:
        loop = asyncio.get_running_loop()
        return await loop.run_in_executor(
            self._pool, functools.partial(self._run, fn, kwargs, _retry_whole, _launch)
        )

    async def watch_window(self, every: float = 15.0) -> None:
        """Quit an Inventor the user closed soon after they close it, not at the next tool call."""
        while True:
            await asyncio.sleep(every)
            await asyncio.get_running_loop().run_in_executor(self._pool, self.close_leftover)

    @contextlib.asynccontextmanager
    async def exclusive(self):
        """Hold the COM thread while something else drives Inventor.

        Used for calls forwarded to Autodesk's own MCP server (a separate process):
        they queue behind our COM work, and our COM work queues behind them, so the
        two never hit Inventor at the same time.
        """
        loop = asyncio.get_running_loop()
        started = threading.Event()
        release = threading.Event()

        def hold() -> None:
            started.set()
            release.wait()

        fut = loop.run_in_executor(self._pool, hold)
        try:
            while not started.is_set() and not fut.done():
                await asyncio.sleep(0.02)
            yield
        finally:
            release.set()


def early_bound(obj: Any) -> Any:
    """Typed wrapper built from the object's *runtime* type info.

    Needed only for methods with [out] parameters (e.g.
    ComponentOccurrence.CreateGeometryProxy), which late binding can't call.
    """
    return gencache.EnsureDispatch(obj._oleobj_ if hasattr(obj, "_oleobj_") else obj)


def unwrap(obj: Any) -> Any:
    return obj._oleobj_ if hasattr(obj, "_oleobj_") else obj


__all__ = [
    "InventorBridge",
    "InventorError",
    "describe_com_error",
    "early_bound",
    "unwrap",
    "win32com",
]
