"""What happens to the connection when the user closes Inventor's window. No Inventor needed."""
import sys
from pathlib import Path
from types import SimpleNamespace

import pytest

if sys.platform != "win32":
    pytest.skip("COM is Windows only", allow_module_level=True)
from inventor_mcp import com_bridge, server


class App:
    def __init__(self, hwnd, visible=True, dirty=()):
        self.MainFrameHWND, self.Visible, self.Caption, self.quits = hwnd, visible, "Inventor", 0
        docs = [SimpleNamespace(DisplayName=n, Dirty=True) for n in dirty]
        self.Documents = SimpleNamespace(Count=len(docs), Item=lambda i: docs[i - 1])

    def Quit(self):
        self.quits += 1


@pytest.fixture
def world(monkeypatch):
    w = SimpleNamespace(active=None, launched=[])
    bridge = com_bridge.InventorBridge()
    apps = {}

    def show(app):
        apps[app.MainFrameHWND] = app
        w.active = app
        return app

    def launch():
        app = show(App(99))
        app.Ready = True
        w.launched.append(app)

    w.show, w.bridge, w.apps = show, bridge, apps
    monkeypatch.setattr(bridge, "_active", lambda: w.active)
    monkeypatch.setattr(com_bridge.win32gui, "IsWindowVisible", lambda h: apps[h].Visible)
    monkeypatch.setattr(com_bridge.win32process, "GetWindowThreadProcessId", lambda h: (0, h * 10))
    monkeypatch.setattr(bridge, "_start", launch)
    return w


def close_window(w, app):
    app.Visible = False
    w.active = None


def test_closed_window_is_quit_and_the_next_inventor_is_used(world):
    first = world.show(App(1))
    assert world.bridge.app() is first
    close_window(world, first)
    second = world.show(App(2))
    assert world.bridge.app() is second
    assert first.quits == 1 and second.quits == 0 and world.launched == []


def test_open_window_is_left_alone(world):
    app = world.show(App(1))
    world.bridge.app()
    world.bridge.close_leftover()
    assert world.bridge.app() is app and app.quits == 0


def test_hidden_on_purpose_is_left_alone(world):
    app = world.show(App(1))
    world.bridge.app()
    app.Visible = False   # still registered with Windows
    world.bridge.close_leftover()
    assert world.bridge.app() is app and app.quits == 0


def test_unsaved_hidden_documents_are_kept_and_reported(world, monkeypatch):
    app = world.show(App(1, dirty=["Plate.ipt"]))
    world.bridge.app()
    close_window(world, app)
    monkeypatch.setattr(server, "bridge", world.bridge)
    monkeypatch.setattr(com_bridge.win32process, "EnumProcesses", lambda: (4, 10))
    status = server.inventor_status(world.bridge.app(launch=False))
    assert app.quits == 0 and status["connected"] is False and "Plate.ipt" in status["warning"]
    monkeypatch.setattr(com_bridge.win32process, "EnumProcesses", lambda: (4,))   # the user ended it
    assert "warning" not in server.inventor_status(world.bridge.app(launch=False))


def test_busy_while_connecting_still_notices_the_window_closing(world, monkeypatch):
    class BusyOnce(App):
        busy = True

        @property
        def MainFrameHWND(self):
            if self.busy:
                self.busy = False
                raise com_bridge.pythoncom.com_error(-2147418111, "Call was rejected by callee.", None, None)
            return 1

        @MainFrameHWND.setter
        def MainFrameHWND(self, _):
            pass

    monkeypatch.setattr(com_bridge.time, "sleep", lambda s: None)
    app = BusyOnce(1)
    world.apps[1], world.active = app, app
    assert world.bridge._run(lambda a: a, {}, True) is app
    close_window(world, app)
    world.bridge.close_leftover()
    assert app.quits == 1


def test_status_says_which_copy_is_running(world, monkeypatch):
    monkeypatch.setattr(server, "bridge", world.bridge)
    copy = server.inventor_status(None)["server"]
    assert copy == {"version": server.__version__, "folder": str(Path(server.__file__).parent)}


def test_status_does_not_start_inventor_but_other_tools_do(world):
    assert world.bridge.app(launch=False) is None and world.launched == []
    assert world.bridge.app() is world.launched[0] and world.launched[0].Visible
