"""MCP server for Autodesk Inventor.

Talks to a running Inventor session through its COM API (Windows only).

Conventions exposed to the model:
  * lengths in millimetres, angles in degrees, mass in kg
    (Inventor's API is centimetres/radians internally; conversion happens here)
  * documents are addressed by full path, file name, or display name;
    omit to use the active document
  * assembly occurrences are addressed by name ("Bracket:1") or by a path
    through sub-assemblies ("Drivetrain:1/Gearbox:1/Shaft:1")
"""

# NOTE: no `from __future__ import annotations` here. Tool signatures are re-wrapped
# in inventor_tool(), and the SDK needs real (not string) annotations to build schemas.
import asyncio
import base64
import inspect
import io
import json
import math
import os
import shutil
import tempfile
import time
import traceback
import uuid
from typing import Any, Literal, Optional, Union

try:  # MCP Python SDK 2.x
    from mcp.server.mcpserver import Image, MCPServer as _Server
    from mcp.server.mcpserver.exceptions import ToolError
    from mcp_types import Icon, ToolAnnotations

    _SDK2 = True
except ImportError:  # SDK 1.x
    from mcp.server.fastmcp import FastMCP as _Server, Image
    from mcp.server.fastmcp.exceptions import ToolError
    from mcp.types import ToolAnnotations

    _SDK2 = False

from contextlib import asynccontextmanager, contextmanager

from . import __version__, adsk_proxy, joints, modeling
from ._env import env_flag
from .com_bridge import InventorBridge, InventorError, early_bound, unwrap

# ---------------------------------------------------------------------------
# Inventor enum values (numeric so we don't depend on the makepy constants cache)
# ---------------------------------------------------------------------------
K_PART = 12290
K_ASSEMBLY = 12291
K_DRAWING = 12292
K_PRESENTATION = 12293
DOC_TYPE_NAMES = {
    K_PART: "part",
    K_ASSEMBLY: "assembly",
    K_DRAWING: "drawing",
    K_PRESENTATION: "presentation",
}
K_METRIC = 8962  # SystemOfMeasureEnum.kMetricSystemOfMeasure

# ViewOrientationTypeEnum
VIEW_ORIENTATIONS = {
    "home": 10753,
    "top": 10754,
    "right": 10755,
    "back": 10756,
    "bottom": 10757,
    "left": 10758,
    "iso_top_right": 10759,
    "iso_top_left": 10760,
    "iso_bottom_right": 10761,
    "iso_bottom_left": 10762,
    "front": 10764,
}
K_NO_INFERENCE = 24833  # InferredTypeEnum.kNoInference

# Origin work planes in every part/assembly definition: 1=YZ, 2=XZ, 3=XY
ORIGIN_PLANES = {"YZ": 1, "XZ": 2, "XY": 3}
ORIGIN_AXES = {"X": 1, "Y": 2, "Z": 3}

PROPERTY_SETS = (
    "Inventor Summary Information",
    "Inventor Document Summary Information",
    "Design Tracking Properties",
    "Inventor User Defined Properties",
)

@asynccontextmanager
async def _lifespan(_server):
    # Mount Autodesk's official Inventor MCP tools (2027.2+) next to ours, if present.
    async with adsk_proxy.mounted(
        mcp, bridge, _await_with_budget, CALL_BUDGET_S, SCRIPTING_ENABLED, _SDK2
    ):
        watch = asyncio.create_task(bridge.watch_window())
        try:
            yield {}
        finally:
            watch.cancel()


def _icon_and_version() -> dict[str, Any]:
    if not _SDK2:   # 1.x servers don't take them
        return {}
    with open(os.path.join(os.path.dirname(__file__), "icon.png"), "rb") as f:
        src = "data:image/png;base64," + base64.b64encode(f.read()).decode()
    return {"icons": [Icon(src=src, mime_type="image/png", sizes=["256x256"])], "version": __version__}


mcp = _Server(
    "inventor",
    **_icon_and_version(),
    lifespan=_lifespan,
    instructions=(
        "Tools for a live Autodesk Inventor session. Units: mm, degrees, kg. "
        "Start with inventor_status or list_documents. For modeling, use the structured tools "
        "(create_sketch, constrain_sketch, extrude, revolve, loft, sweep, create_sketch_3d, add_holes, patterns, mirror_features, "
        "fillet_edges, chamfer_edges, add_face_constraint, measure, export_parts, create_drawing) "
        "before reaching for scripts. Use capture_view to see the "
        "model after changes. Parameter edits are the safest way to change "
        "geometry; prefer them over rebuilding features. Occurrence names look "
        "like 'Part:1'; use '/' to reach into sub-assemblies. To lighten a flat "
        "plate, call plan_lightening_pockets, show the user the preview, then "
        "apply_lightening_pockets with the plan_id. To fill an assembly's lined-up holes with "
        "bearings, shafts, bolts, belts, gears and motors, call plan_auto_assembly, show the user "
        "the plan, and call apply_auto_assembly only after they agree. For one hole or belt use insert_part, "
        "and search_parts to find vendor parts. Every sketch you create or edit must "
        "end fully dimensioned (Sketch.ConstraintStatus == 51713), except lightening-pocket "
        "sketches and data-driven geometry (computed by a simulation or fitted to data, e.g. a "
        "simulated ball path or dozens of loft sections), which stay undimensioned; mark those "
        "data_driven and name them after their source. When geometry is better found by "
        "simulation than by hand (trajectories, clearances along a path), compute it with "
        "run_inventor_script if code execution is on, then build it with create_sketch_3d / "
        "loft / sweep. Dimension from design intent, not just the "
        "origin: mating hole patterns get their spacing plus one location from the feature "
        "they line up with; goBILDA grid holes from an anchor hole in multiples of the 8/24 mm "
        "pitch; parts driven by motion from axle/wheel centres or parameters. Use the origin "
        "only where it means something (e.g. the part is modelled around it), and prefer the "
        "base sketch or origin planes over late model edges as references. To join two parts, use add_joint "
        "(from the user's selection, or occurrence + approximate point hints). If a tool answers "
        "status='still_running', call job_result with its job_id; never re-run "
        "the tool. Nothing is saved unless save_document is called. Tools whose "
        "description starts with '[Autodesk official tool' come from Autodesk's own "
        "Inventor MCP server (iLogic, Model States, iParts, PDF/image export); they use "
        "Inventor's document units and full file paths. "
        "SAFETY (a hung Inventor loses the user's work): after any COM exception, stop; do "
        "not retry the same goal with a different, riskier API call. Inspect state with a "
        "read-only call and tell the user before trying again. Never Merge a point into a "
        "projected/reference sketch point; to put geometry on the origin, build it on the "
        "projected origin point. Keep each script to one modifying step and verify it "
        "(ConstraintStatus, HealthStatus) before the next. If an object suddenly lacks "
        "expected attributes (AttributeError on a Sketch, Feature, ...), treat the document "
        "as corrupted and stop calling into it. Keep COM scripts light: no per-vertex loops "
        "or MeasureTools sweeps over assemblies."
    ),
)
if _SDK2:
    adsk_proxy.watch_clients(mcp)
bridge = InventorBridge()


# Some MCP bridges (e.g. a remote desktop link) give up on a call after ~60 s while
# Inventor keeps working. Calls that run longer than this budget return a job id
# instead; job_result() collects the outcome. Re-running the tool would do it twice.
CALL_BUDGET_S = float(os.environ.get("INVENTOR_MCP_CALL_BUDGET", "45"))
JOBS: dict[str, dict[str, Any]] = {}


def _register_job(tool_name: str, fut: "asyncio.Future") -> str:
    now = time.time()
    for jid in [j for j, v in JOBS.items() if v["future"].done() and now - v["started"] > 3600]:
        JOBS.pop(jid, None)  # finished long ago and never collected
    job_id = uuid.uuid4().hex[:8]
    JOBS[job_id] = {"tool": tool_name, "future": fut, "started": now}
    return job_id


def _as_tool_error(exc: BaseException) -> ToolError:
    if isinstance(exc, ToolError):
        return exc
    if isinstance(exc, InventorError):
        return ToolError(str(exc))
    # Local server: show the real reason so the model can correct itself.
    return ToolError(f"{type(exc).__name__}: {exc}")


async def _await_with_budget(fut: "asyncio.Future", tool_name: str, budget: float):
    try:
        return await asyncio.wait_for(asyncio.shield(fut), timeout=budget)
    except asyncio.CancelledError:
        # The client gave up, but Inventor keeps working; track it so the busy guard knows.
        if not fut.done():
            _register_job(tool_name, fut)
        raise
    except asyncio.TimeoutError:
        job_id = _register_job(tool_name, fut)
        return {
            "status": "still_running",
            "job_id": job_id,
            "tool": tool_name,
            "message": (
                "Inventor is still working on this. Call job_result with this job_id to "
                "get the outcome. Do NOT call the tool again; that would repeat the change."
            ),
        }
    except Exception as exc:
        raise _as_tool_error(exc) from exc


def _busy_status(busy: list) -> dict[str, Any]:
    """inventor_status while a job holds the COM thread: answer without queueing behind it."""
    now = time.time()
    return {
        "connected": None,
        "busy": True,
        "jobs": [
            {"job_id": jid, "tool": j["tool"], "running_s": round(now - j["started"], 1)}
            for jid, j in busy
        ],
        "message": (
            "Inventor is still working on an earlier call, so it was not queried. Call "
            "job_result with the job_id to wait for it. If it has run for minutes, ask the user "
            "to look for an open dialog in Inventor and close it. If Inventor is frozen, the user "
            "can end it in Task Manager (unsaved work is lost): the stuck call then fails, and "
            "the next call reconnects without restarting this server."
        ),
    }


def inventor_tool(fn=None, *, retry: bool = False, read_only: bool = False, destructive: bool = False,
                  launch: bool = True):
    """Register ``fn(app, **kwargs)`` as an MCP tool that runs on the COM thread.

    retry=True: the tool is read-only or idempotent, so the whole call may be re-run when
    Inventor rejects a call as busy. Leave it False for anything that adds or deletes.
    read_only / destructive: tool annotations clients use to decide what needs approval.
    read_only means the model and files are untouched; destructive means it deletes,
    overwrites or discards something.
    launch=False: don't start Inventor for this; ``app`` is None when it isn't running.
    """
    if fn is None:
        return lambda f: inventor_tool(f, retry=retry, read_only=read_only, destructive=destructive, launch=launch)
    sig = inspect.signature(fn)
    params = list(sig.parameters.values())[1:]  # drop `app`

    async def wrapper(**kwargs: Any):
        busy = [(jid, j) for jid, j in JOBS.items() if not j["future"].done()]
        if busy:
            if fn.__name__ == "inventor_status":
                return _busy_status(busy)
            jid, job = busy[0]
            raise ToolError(
                f"Inventor is still busy with job {jid} ({job['tool']}); it may be hung. Call "
                f"job_result('{jid}') or inventor_status, or ask the user to check Inventor. "
                "No new calls until it finishes."
            )
        fut = asyncio.ensure_future(bridge.call(fn, _retry_whole=retry, _launch=launch, **kwargs))
        return await _await_with_budget(fut, fn.__name__, CALL_BUDGET_S)

    wrapper.__name__ = fn.__name__
    wrapper.__qualname__ = fn.__name__
    wrapper.__doc__ = fn.__doc__
    wrapper.__module__ = fn.__module__
    wrapper.__signature__ = sig.replace(  # type: ignore[attr-defined]
        parameters=params, return_annotation=inspect.Signature.empty
    )
    wrapper.__annotations__ = {
        p.name: p.annotation for p in params if p.annotation is not inspect.Parameter.empty
    }
    _add_tool(wrapper, fn.__name__, fn.__doc__, ToolAnnotations(
        readOnlyHint=read_only,
        destructiveHint=destructive and not read_only,
        idempotentHint=retry or read_only,
        openWorldHint=False,
    ))
    return fn


READ_ONLY_TOOLS: set[str] = set()   # `inventor-mcp install` offers to pre-allow these in Claude Code


def _add_tool(fn, name: str, doc: Optional[str], annotations: Any) -> None:
    if annotations.model_dump(by_alias=True)["readOnlyHint"]:   # SDK 1.x and 2.x name the attribute differently
        READ_ONLY_TOOLS.add(name)
    try:
        # plain JSON text results; no output schemas to keep in sync
        mcp.add_tool(fn, name=name, description=doc, annotations=annotations, structured_output=False)
    except TypeError:  # older 1.x without structured_output
        mcp.add_tool(fn, name=name, description=doc, annotations=annotations)


async def job_result(job_id: str, wait_seconds: float = 40.0):
    """Collect the result of a tool call that reported status 'still_running'. Waits up to wait_seconds (max 45) and reports again if Inventor is still busy."""
    job = JOBS.get(job_id)
    if job is None:
        raise ToolError(f"No running job '{job_id}'. It may already have been collected.")
    fut = job["future"]
    try:
        res = await asyncio.wait_for(asyncio.shield(fut), timeout=max(0.0, min(wait_seconds, CALL_BUDGET_S)))
    except asyncio.TimeoutError:
        return {"status": "still_running", "job_id": job_id, "tool": job["tool"],
                "elapsed_s": round(time.time() - job["started"], 1)}
    except Exception as exc:
        JOBS.pop(job_id, None)
        raise _as_tool_error(exc) from exc
    JOBS.pop(job_id, None)
    return res


_add_tool(job_result, "job_result", job_result.__doc__,
          ToolAnnotations(readOnlyHint=True, idempotentHint=True, openWorldHint=False))


# ---------------------------------------------------------------------------
# helpers (all run on the COM thread)
# ---------------------------------------------------------------------------
def items(collection: Any):
    """Iterate a 1-based Inventor collection."""
    for i in range(1, collection.Count + 1):
        yield collection.Item(i)


def to_mm(cm: float) -> float:
    return round(cm * 10.0, 6)


def to_cm(mm: float) -> float:
    return mm / 10.0


def point_mm(p: Any) -> list[float]:
    return [to_mm(p.X), to_mm(p.Y), to_mm(p.Z)]


def com_type(obj: Any) -> Optional[str]:
    """Interface name of a COM object, e.g. 'ExtrudeFeature'."""
    try:
        return unwrap(obj).GetTypeInfo().GetDocumentation(-1)[0]
    except Exception:
        return None


def safe(fn, default=None):
    try:
        return fn()
    except Exception:
        return default


def doc_type(doc: Any) -> str:
    return DOC_TYPE_NAMES.get(doc.DocumentType, str(doc.DocumentType))


def find_document(app: Any, document: Optional[str]) -> Any:
    if not document:
        doc = app.ActiveDocument
        if doc is None:
            raise InventorError("No document is open in Inventor.")
        return doc
    key = document.strip().lower().replace("/", "\\")
    visible = list(items(app.Documents.VisibleDocuments))
    seen = {(d.FullFileName or "").lower() + "|" + (d.DisplayName or "").lower() for d in visible}
    hidden = [d for d in items(app.Documents)
              if (d.FullFileName or "").lower() + "|" + (d.DisplayName or "").lower() not in seen]
    docs = visible + hidden  # open windows win over parts loaded behind an assembly/drawing

    def full(d):
        return (d.FullFileName or "").lower()

    # Most specific first: full path, then the document's own name, then file name / stem.
    tests = (
        lambda d: full(d) == key,
        lambda d: (d.DisplayName or "").lower() == key,
        lambda d: key in (os.path.basename(full(d)), os.path.splitext(os.path.basename(full(d)))[0]),
    )
    for test in tests:
        hits = [d for d in docs if test(d)]
        if hits:
            if len(hits) > 1 and (hits[0] not in visible or hits[1] in visible):  # docs lists visible first
                raise InventorError(
                    f"'{document}' matches several documents: " + ", ".join(d.FullFileName or d.DisplayName for d in hits)
                )
            return hits[0]
    candidates = [d for d in docs if ("\\" in key and full(d).endswith(key))
                  or ("\\" not in key and key in os.path.basename(full(d)))]
    if len(candidates) == 1:
        return candidates[0]
    if candidates:
        raise InventorError(
            f"'{document}' matches several open documents: "
            + ", ".join(d.FullFileName or d.DisplayName for d in candidates)
        )
    raise InventorError(
        f"No open document matches '{document}'. Use list_documents or open_document."
    )


def require(doc: Any, *kinds: int) -> Any:
    if doc.DocumentType not in kinds:
        wanted = " or ".join(DOC_TYPE_NAMES[k] for k in kinds)
        raise InventorError(
            f"'{doc.DisplayName}' is a {doc_type(doc)}; this tool needs a {wanted}."
        )
    return doc


def component_definition(doc: Any) -> Any:
    require(doc, K_PART, K_ASSEMBLY)
    return doc.ComponentDefinition


def find_occurrence(asm_def: Any, path: str) -> Any:
    rest = path.replace("\\", "/").strip("/")
    if not rest:
        raise InventorError("Empty occurrence path.")
    collection = asm_def.Occurrences
    occ, where = None, "the top level"
    while rest:
        # by whole names, longest first: a name can have a slash itself ("Screw 10 - 24 x 1/2:1")
        for candidate in sorted(items(collection), key=lambda o: -len(o.Name)):
            name = candidate.Name
            if (rest + "/").lower().startswith(name.lower() + "/"):
                break
        else:
            available = ", ".join(o.Name for o in items(collection))
            raise InventorError(
                f"No occurrence '{rest}' under {where}. Available: {available}"
            )
        occ, where = candidate, name
        rest = rest[len(name):].strip("/")
        collection = occ.SubOccurrences
    return occ


def resolve_document(app: Any, ref: Optional[str], kinds: tuple = ()) -> Any:
    """Document by open-document name/path, by occurrence path in the active assembly
    ("Turret_Plate:1", "Sub:1/Plate:2"), or by file path on disk (opened)."""
    if not ref:
        doc = find_document(app, None)
    else:
        doc = None
        try:
            doc = find_document(app, ref)
        except InventorError:
            active = app.ActiveDocument
            if active is not None and active.DocumentType == K_ASSEMBLY and ":" in ref:
                doc = find_occurrence(active.ComponentDefinition, ref).Definition.Document
            elif os.path.exists(ref):
                doc = app.Documents.Open(ref, False)
            else:
                raise
    if kinds:
        require(doc, *kinds)
    return doc


def open_for_edit(app: Any, doc: Any) -> Any:
    """Give a document its own window before editing it, like editing in the UI does,
    so the user can see (and undo/inspect) what changed."""
    if not doc.FullFileName:  # never saved: it already has its own window, and Open("") fails
        return doc
    return app.Documents.Open(doc.FullFileName, True)


def occurrence_summary(occ: Any) -> dict[str, Any]:
    t = safe(lambda: occ.Transformation.Translation)
    info: dict[str, Any] = {
        "name": occ.Name,
        "file": safe(lambda: occ.ReferencedDocumentDescriptor.FullDocumentName),
        "type": safe(lambda: DOC_TYPE_NAMES.get(occ.DefinitionDocumentType)),
        "grounded": safe(lambda: bool(occ.Grounded)),
        "suppressed": safe(lambda: bool(occ.Suppressed)),
        "visible": safe(lambda: bool(occ.Visible)),
        "adaptive": safe(lambda: bool(occ.Adaptive)),
    }
    if t is not None:
        info["position_mm"] = [to_mm(t.X), to_mm(t.Y), to_mm(t.Z)]
    return info


def build_matrix(app: Any, x: float, y: float, z: float, rx: float, ry: float, rz: float) -> Any:
    tg = app.TransientGeometry
    m = tg.CreateMatrix()
    origin = tg.CreatePoint(0, 0, 0)
    for angle, axis in ((rx, (1, 0, 0)), (ry, (0, 1, 0)), (rz, (0, 0, 1))):
        if angle:
            r = tg.CreateMatrix()
            r.SetToRotation(math.radians(angle), tg.CreateVector(*axis), origin)
            m.TransformBy(r)
    m.SetTranslation(tg.CreateVector(to_cm(x), to_cm(y), to_cm(z)))
    return m


def origin_entity(app: Any, asm_def: Any, occurrence: Optional[str], name: str) -> Any:
    """Origin plane/axis of an occurrence (as an assembly proxy) or of the assembly."""
    key = name.upper()
    if key in ORIGIN_PLANES:
        pick = lambda d: d.WorkPlanes.Item(ORIGIN_PLANES[key])  # noqa: E731
    elif key in ORIGIN_AXES:
        pick = lambda d: d.WorkAxes.Item(ORIGIN_AXES[key])  # noqa: E731
    else:
        raise InventorError(f"Unknown origin entity '{name}'. Use XY, XZ, YZ, X, Y or Z.")
    if not occurrence or occurrence.strip().lower() in ("root", "assembly", "<assembly>"):
        return pick(asm_def)
    occ = find_occurrence(asm_def, occurrence)
    entity = pick(occ.Definition)
    try:
        return occ.CreateGeometryProxy(entity)
    except Exception:
        # late binding can't handle the [out] parameter; fall back to a typed wrapper
        return early_bound(occ).CreateGeometryProxy(unwrap(entity))


def parameter_info(doc: Any, p: Any) -> dict[str, Any]:
    uom = doc.UnitsOfMeasure
    return {
        "name": p.Name,
        "expression": safe(lambda: p.Expression),
        "value": safe(lambda: uom.GetStringFromValue(p.Value, p.Units)),
        "units": safe(lambda: p.Units),
        "comment": safe(lambda: p.Comment) or None,
        "key": safe(lambda: bool(p.IsKey)),
    }


def find_parameter(params: Any, name: str) -> Any:
    for p in items(params):
        if p.Name == name:
            return p
    for p in items(params):
        if p.Name.lower() == name.lower():
            return p
    raise InventorError(f"No parameter named '{name}'.")


def find_property(doc: Any, name: str) -> Optional[Any]:
    for pset in items(doc.PropertySets):
        for prop in items(pset):
            if prop.Name.lower() == name.lower() or (
                safe(lambda: prop.DisplayName) or ""
            ).lower() == name.lower():
                return prop
    return None


@contextmanager
def transaction(app: Any, doc: Any, label: str):
    """One undo step; rolled back if the body raises."""
    txn = app.TransactionManager.StartTransaction(doc, label)
    try:
        yield txn
    except BaseException:
        safe(lambda: txn.Abort())
        raise
    txn.End()


def json_value(v: Any) -> Any:
    if v is None or isinstance(v, (bool, int, float, str)):
        return v
    return str(v)


# ---------------------------------------------------------------------------
# session & documents
# ---------------------------------------------------------------------------
@inventor_tool(retry=True, read_only=True, launch=False)
def inventor_status(app):
    """Check the Inventor connection: version, active document, open document count, and which copy of this server
    is running. Doesn't start Inventor."""
    unsaved = bridge.left_open()
    server = {"server": {"version": __version__, "folder": os.path.dirname(__file__)}}
    left_open = {} if not unsaved else {"warning": (
        "The user closed an Inventor window while these hidden documents had unsaved changes, so that Inventor is still "
        f"running with no window: {', '.join(unsaved)}. Tell the user; ending it in Task Manager discards them.")}
    if app is None:
        return {"connected": False, **server, "scripting_enabled": SCRIPTING_ENABLED, **left_open,
                "message": "Inventor isn't running. " + ("The next tool that needs it will start it."
                                                         if bridge.launch_if_missing else "Ask the user to start it.")}
    active = app.ActiveDocument
    return {
        **left_open,
        "connected": True,
        **server,
        "version": safe(lambda: app.SoftwareVersion.DisplayVersion),
        "project": safe(lambda: app.DesignProjectManager.ActiveDesignProject.FullFileName),
        "active_document": None
        if active is None
        else {"name": active.DisplayName, "type": doc_type(active), "path": active.FullFileName},
        "open_documents": app.Documents.VisibleDocuments.Count,
        "scripting_enabled": SCRIPTING_ENABLED,
        "autodesk_mcp": {
            "enabled": adsk_proxy.STATUS["enabled"],
            "tool_count": len(adsk_proxy.STATUS["tools"]),
            "exe": adsk_proxy.STATUS["exe"],
            "error": adsk_proxy.STATUS["error"],
        },
    }


@inventor_tool(retry=True, read_only=True)
def list_documents(app, include_hidden: bool = False):
    """List documents open in Inventor. Hidden ones are parts loaded by open assemblies."""
    coll = app.Documents if include_hidden else app.Documents.VisibleDocuments
    active = safe(lambda: app.ActiveDocument.FullFileName)
    return [
        {
            "name": d.DisplayName,
            "type": doc_type(d),
            "path": d.FullFileName,
            "dirty": safe(lambda: bool(d.Dirty)),
            "active": d.FullFileName == active,
        }
        for d in items(coll)
    ]


@inventor_tool(retry=True)
def open_document(app, path: str, visible: bool = True):
    """Open an .ipt/.iam/.idw/.dwg/.ipn (or STEP etc.) file from disk and make it active."""
    if not os.path.exists(path):
        raise InventorError(f"File not found: {path}")
    doc = app.Documents.Open(path, visible)
    if visible:
        safe(lambda: doc.Activate())
    return {"name": doc.DisplayName, "type": doc_type(doc), "path": doc.FullFileName}


@inventor_tool
def new_document(
    app,
    kind: Literal["part", "assembly", "drawing"] = "part",
    template: Optional[str] = None,
):
    """Create a new, unsaved part/assembly/drawing from the default metric template (or a given .ipt/.iam/.idw template)."""
    dtype = {"part": K_PART, "assembly": K_ASSEMBLY, "drawing": K_DRAWING}[kind]
    tpl = template or app.FileManager.GetTemplateFile(dtype, K_METRIC)
    doc = app.Documents.Add(dtype, tpl, True)
    return {"name": doc.DisplayName, "type": doc_type(doc), "template": tpl}


@inventor_tool(retry=True)
def activate_document(app, document: str):
    """Bring an open document to the front so it becomes the active one."""
    doc = find_document(app, document)
    doc.Activate()
    return {"active": doc.DisplayName}


@inventor_tool(retry=True, destructive=True)
def save_document(app, document: Optional[str] = None, save_as: Optional[str] = None):
    """Save a document. With save_as, saves under a new path (native formats only; use export_document for STEP/STL/PDF)."""
    doc = find_document(app, document)
    if save_as:
        doc.SaveAs(save_as, False)
    else:
        if not doc.FullFileName:
            raise InventorError("Document has never been saved; pass save_as with a full path.")
        doc.Save()
    return {"saved": doc.FullFileName}


@inventor_tool(destructive=True)
def close_document(
    app, document: Optional[str] = None, save: bool = False, discard_changes: bool = False
):
    """Close a document. If it has unsaved changes the call is refused unless save=True (save first) or discard_changes=True (lose them); ask the user which."""
    doc = find_document(app, document)
    name = doc.DisplayName
    dirty = safe(lambda: bool(doc.Dirty), True)
    if save:
        if not doc.FullFileName:
            # Save() on a never-saved document can open a modal Save As dialog and hang COM.
            raise InventorError("Document has never been saved; use save_document with save_as first.")
        doc.Save()
    elif dirty and not discard_changes:
        raise InventorError(
            f"'{name}' has unsaved changes. Pass save=True to keep them or "
            "discard_changes=True to lose them; ask the user which."
        )
    doc.Close(True)  # SkipSave=True: we saved explicitly above if asked
    return {"closed": name, "saved": save, "discarded_changes": bool(dirty and not save)}


@inventor_tool(retry=True, read_only=True)
def get_document_info(app, document: Optional[str] = None):
    """Summary of a document: type, path, units, counts of features/sketches/parameters or occurrences/constraints, drawing sheets."""
    doc = find_document(app, document)
    info: dict[str, Any] = {
        "name": doc.DisplayName,
        "type": doc_type(doc),
        "path": doc.FullFileName,
        "dirty": safe(lambda: bool(doc.Dirty)),
        "length_units": safe(lambda: doc.UnitsOfMeasure.GetStringFromType(doc.UnitsOfMeasure.LengthUnits)),
        "part_number": safe(lambda: doc.PropertySets.Item("Design Tracking Properties").Item("Part Number").Value),
    }
    if doc.DocumentType in (K_PART, K_ASSEMBLY):
        cd = doc.ComponentDefinition
        info["parameters"] = safe(lambda: cd.Parameters.Count)
        info["features"] = safe(lambda: cd.Features.Count)
        if doc.DocumentType == K_PART:
            info["sketches"] = safe(lambda: cd.Sketches.Count)
            info["solid_bodies"] = safe(lambda: cd.SurfaceBodies.Count)
            info["material"] = safe(lambda: doc.ActiveMaterial.DisplayName)
            info["sheet_metal"] = com_type(cd) == "SheetMetalComponentDefinition"
        else:
            info["occurrences"] = cd.Occurrences.Count
            info["all_leaf_occurrences"] = safe(lambda: cd.Occurrences.AllLeafOccurrences.Count)
            info["constraints"] = safe(lambda: cd.Constraints.Count)
            info["joints"] = safe(lambda: cd.Joints.Count)
    elif doc.DocumentType == K_DRAWING:
        info["sheets"] = [
            {"name": s.Name, "views": s.DrawingViews.Count} for s in items(doc.Sheets)
        ]
    return info


@inventor_tool(retry=True)
def rebuild_document(app, document: Optional[str] = None, full_rebuild: bool = False):
    """Update the model after changes. full_rebuild recomputes every feature (slower; use when things look stale)."""
    doc = find_document(app, document)
    if full_rebuild:
        doc.Rebuild()
    else:
        doc.Update()
    return {"updated": doc.DisplayName, "full_rebuild": full_rebuild}


# ---------------------------------------------------------------------------
# viewing
# ---------------------------------------------------------------------------
@inventor_tool(retry=True)
def capture_view(
    app,
    orientation: Literal[
        "current", "home", "front", "back", "top", "bottom", "left", "right",
        "iso_top_right", "iso_top_left", "iso_bottom_right", "iso_bottom_left",
    ] = "current",
    fit: bool = True,
    width: int = 1280,
    height: int = 800,
    document: Optional[str] = None,
):
    """Screenshot of the Inventor graphics window for a document. Optionally reorients the camera first (this changes the user's view)."""
    if document:
        find_document(app, document).Activate()
    view = app.ActiveView
    if view is None:
        raise InventorError("No graphics view is open.")
    cam = view.Camera
    if orientation != "current":
        cam.ViewOrientationType = VIEW_ORIENTATIONS[orientation]
    if fit:
        cam.Fit()
    cam.Apply()
    safe(lambda: view.Update())

    width = max(200, min(width, 3840))
    height = max(200, min(height, 2160))
    tmpdir = tempfile.mkdtemp(prefix="inventor_mcp_")
    try:
        return _save_view_image(view, tmpdir, width, height)
    finally:
        shutil.rmtree(tmpdir, ignore_errors=True)


def _save_view_image(view: Any, tmpdir: str, width: int, height: int):
    png = os.path.join(tmpdir, "view.png")
    try:
        view.SaveAsBitmap(png, width, height)
        with open(png, "rb") as f:
            return Image(data=f.read(), format="png")
    except Exception:
        # Some versions only write BMP from this call; convert if Pillow is around.
        bmp = os.path.join(tmpdir, "view.bmp")
        view.SaveAsBitmap(bmp, width, height)
        try:
            from PIL import Image as PILImage

            buf = io.BytesIO()
            PILImage.open(bmp).save(buf, format="PNG")
            return Image(data=buf.getvalue(), format="png")
        except ImportError:
            with open(bmp, "rb") as f:
                return Image(data=f.read(), format="bmp")


@inventor_tool(retry=True, read_only=True)
def get_selection(app, document: Optional[str] = None):
    """What the user currently has selected in Inventor (faces, edges, occurrences, features...). Useful for 'this part' / 'that face'. Circular edges report center/radius/axis and planar faces center/normal (assembly mm), usable as near_mm hints for add_joint."""
    doc = find_document(app, document)
    out = []
    for obj in items(doc.SelectSet):
        entry: dict[str, Any] = {"type": com_type(obj)}
        for attr in ("Name", "DisplayName"):
            v = safe(lambda: getattr(obj, attr))
            if v:
                entry[attr.lower()] = v
                break
        cont = safe(lambda: obj.ContainingOccurrence)
        if cont is not None:
            entry["occurrence"] = safe(lambda: cont.Name)
        area = safe(lambda: obj.Evaluator.Area)
        if area is not None:
            entry["area_mm2"] = round(area * 100.0, 4)
        geo = safe(lambda: joints.describe(obj), {})
        if geo.get("kind") not in (None, "unknown"):
            entry["geometry"] = {k: v for k, v in geo.items() if k not in ("occurrence", "area_mm2")}
        out.append(entry)
    return {"count": len(out), "items": out}


# ---------------------------------------------------------------------------
# parameters & properties
# ---------------------------------------------------------------------------
@inventor_tool(retry=True, read_only=True)
def list_parameters(
    app,
    document: Optional[str] = None,
    kind: Literal["all", "user", "model", "reference"] = "all",
    name_filter: Optional[str] = None,
):
    """List parameters with expressions and evaluated values (document units). Model parameters are d0, d1...; user parameters are named ones."""
    doc = find_document(app, document)
    params = component_definition(doc).Parameters
    source = {
        "all": params,
        "user": params.UserParameters,
        "model": params.ModelParameters,
        "reference": params.ReferenceParameters,
    }[kind]
    out = [parameter_info(doc, p) for p in items(source)]
    if name_filter:
        out = [p for p in out if name_filter.lower() in p["name"].lower()]
    return out


@inventor_tool(retry=True)
def set_parameters(app, changes: dict[str, str], document: Optional[str] = None, update: bool = True):
    """Set parameter expressions, e.g. {"Length": "120 mm", "d3": "Length / 2", "Angle": "30 deg"}. Updates the model afterward."""
    doc = find_document(app, document)
    params = component_definition(doc).Parameters
    results = {}
    with transaction(app, doc, "MCP set_parameters"):
        for name, expression in changes.items():
            try:
                p = find_parameter(params, name)
                old = p.Expression
                p.Expression = str(expression)
            except Exception as exc:
                raise InventorError(
                    f"Setting '{name}' = '{expression}' failed ({exc}); no parameters were changed."
                ) from exc
            results[p.Name] = {"from": old, "to": p.Expression}
        if update:
            doc.Update()
    health = safe(lambda: doc.ComponentDefinition.HealthStatus)
    return {"changed": results, "updated": update, "health_status": health}


@inventor_tool
def add_user_parameter(
    app,
    name: str,
    expression: str,
    units: str = "mm",
    comment: Optional[str] = None,
    document: Optional[str] = None,
):
    """Create a user parameter. units: 'mm', 'in', 'deg', 'ul' (unitless), 'kg', etc."""
    doc = find_document(app, document)
    p = component_definition(doc).Parameters.UserParameters.AddByExpression(name, expression, units)
    if comment:
        p.Comment = comment
    return parameter_info(doc, p)


@inventor_tool(retry=True, read_only=True)
def get_iproperties(app, document: Optional[str] = None, include_empty: bool = False):
    """Read iProperties (Part Number, Description, Material, Designer, custom properties...)."""
    doc = find_document(app, document)
    out: dict[str, dict[str, Any]] = {}
    for set_name in PROPERTY_SETS:
        pset = safe(lambda: doc.PropertySets.Item(set_name))
        if pset is None:
            continue
        values = {}
        for prop in items(pset):
            v = safe(lambda: prop.Value)
            if include_empty or v not in (None, ""):
                values[prop.Name] = json_value(v)
        out[set_name] = values
    return out


@inventor_tool
def set_iproperties(app, values: dict[str, str], document: Optional[str] = None):
    """Set iProperties by name, e.g. {"Part Number": "TRC-26-104", "Description": "Turret plate"}. Unknown names become custom properties."""
    doc = find_document(app, document)
    done = {}
    for name, value in values.items():
        prop = find_property(doc, name)
        if prop is not None:
            prop.Value = value
            done[name] = "updated"
        else:
            doc.PropertySets.Item("Inventor User Defined Properties").Add(value, name)
            done[name] = "created (custom)"
    return done


@inventor_tool(retry=True)
def set_material(app, material: str, document: Optional[str] = None):
    """Assign a material to a part by its display name (e.g. 'Aluminum 6061', 'Steel', 'ABS Plastic')."""
    doc = require(find_document(app, document), K_PART)
    asset = None
    for lib in items(app.AssetLibraries):
        for a in items(lib.MaterialAssets):
            if a.DisplayName.lower() == material.lower():
                asset = a
                break
        if asset:
            break
    if asset is None:
        raise InventorError(f"Material '{material}' not found in the loaded material libraries.")
    local = safe(lambda: doc.MaterialAssets.Item(asset.Name))
    if local is None:
        local = asset.CopyTo(doc)
    doc.ActiveMaterial = local
    doc.Update()
    return {"material": doc.ActiveMaterial.DisplayName}


# ---------------------------------------------------------------------------
# parts: features, physical properties, simple modeling
# ---------------------------------------------------------------------------
@inventor_tool(retry=True, read_only=True)
def list_features(app, document: Optional[str] = None):
    """Feature tree of a part (or assembly features): name, type, suppressed, health."""
    doc = find_document(app, document)
    out = []
    for f in items(component_definition(doc).Features):
        out.append(
            {
                "name": f.Name,
                "type": com_type(f),
                "suppressed": safe(lambda: bool(f.Suppressed)),
                "health_status": safe(lambda: f.HealthStatus),
            }
        )
    return out


@inventor_tool(retry=True)
def set_features_suppressed(app, features: list[str], suppressed: bool = True, document: Optional[str] = None):
    """Suppress or unsuppress features by name."""
    doc = find_document(app, document)
    feats = component_definition(doc).Features
    done = []
    with transaction(app, doc, "MCP set_features_suppressed"):
        for name in features:
            f = safe(lambda: feats.Item(name))
            if f is None:
                raise InventorError(f"No feature named '{name}'; nothing was changed. Use list_features.")
            f.Suppressed = suppressed
            done.append(f.Name)
        doc.Update()
    return {"features": done, "suppressed": suppressed}


@inventor_tool(retry=True, read_only=True)
def get_physical_properties(app, document: Optional[str] = None, occurrence: Optional[str] = None):
    """Mass, volume, surface area, centre of mass and bounding box of a part or assembly (or one occurrence in an assembly)."""
    doc = find_document(app, document)
    target = component_definition(doc)
    label = doc.DisplayName
    if occurrence:
        require(doc, K_ASSEMBLY)
        occ = find_occurrence(target, occurrence)
        target = occ
        label = occ.Name
    mp = target.MassProperties
    box = target.RangeBox
    lo, hi = point_mm(box.MinPoint), point_mm(box.MaxPoint)
    return {
        "of": label,
        "mass_kg": round(mp.Mass, 6),
        "volume_mm3": round(mp.Volume * 1000.0, 3),
        "area_mm2": round(mp.Area * 100.0, 3),
        "center_of_mass_mm": point_mm(mp.CenterOfMass),
        "bounding_box_mm": {"min": lo, "max": hi, "size": [round(b - a, 4) for a, b in zip(lo, hi)]},
        "material": safe(lambda: doc.ActiveMaterial.DisplayName) if doc.DocumentType == K_PART else None,
    }


@inventor_tool
def fillet_all_edges(app, radius: float, feature: Optional[str] = None, document: Optional[str] = None):
    """Fillet every edge of one feature (by name) or of the first solid body. radius in mm."""
    doc = require(find_document(app, document), K_PART)
    cd = doc.ComponentDefinition
    edges = app.TransientObjects.CreateEdgeCollection()
    if feature:
        source = cd.Features.Item(feature).Faces
        seen = set()
        for face in items(source):
            for e in items(face.Edges):
                key = safe(lambda: e.TransientKey)
                if key not in seen:
                    seen.add(key)
                    edges.Add(e)
    else:
        for e in items(cd.SurfaceBodies.Item(1).Edges):
            edges.Add(e)
    f = cd.Features.FilletFeatures.AddSimple(edges, to_cm(radius))
    return {"feature": f.Name, "edges": edges.Count, "health_status": safe(lambda: f.HealthStatus)}


# ---------------------------------------------------------------------------
# assemblies
# ---------------------------------------------------------------------------
@inventor_tool(retry=True, read_only=True)
def get_assembly_tree(app, document: Optional[str] = None, max_depth: int = 3):
    """Occurrence tree of an assembly with file, position (mm), grounded/suppressed/visible flags."""
    doc = require(find_document(app, document), K_ASSEMBLY)

    def walk(collection: Any, depth: int) -> list[dict[str, Any]]:
        out = []
        for occ in items(collection):
            node = occurrence_summary(occ)
            if depth < max_depth and not node.get("suppressed"):
                subs = safe(lambda: occ.SubOccurrences)
                if subs is not None and subs.Count:
                    node["children"] = walk(subs, depth + 1)
            out.append(node)
        return out

    return {"assembly": doc.DisplayName, "occurrences": walk(doc.ComponentDefinition.Occurrences, 1)}


@inventor_tool(retry=True, read_only=True)
def get_bill_of_materials(app, document: Optional[str] = None, structured: bool = False):
    """BOM rows: item, quantity, part number, description, file. Parts-only view by default; structured=True for top-level structured view."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    bom = doc.ComponentDefinition.BOM
    flag = "StructuredViewEnabled" if structured else "PartsOnlyViewEnabled"
    was_enabled = safe(lambda: bool(getattr(bom, flag)))
    was_dirty = safe(lambda: bool(doc.Dirty))
    try:
        setattr(bom, flag, True)
        return _bom_rows(bom.BOMViews.Item("Structured" if structured else "Parts Only"))
    finally:
        # Reading the BOM shouldn't leave the assembly modified.
        if was_enabled is False:
            safe(lambda: setattr(bom, flag, False))
        if was_dirty is False:
            safe(lambda: setattr(doc, "Dirty", False))


def _bom_rows(view: Any) -> list:
    rows = []
    for row in items(view.BOMRows):
        cdef = row.ComponentDefinitions.Item(1)
        rdoc = cdef.Document
        props = rdoc.PropertySets.Item("Design Tracking Properties")
        rows.append(
            {
                "item": safe(lambda: row.ItemNumber),
                "quantity": safe(lambda: row.ItemQuantity),
                "part_number": safe(lambda: props.Item("Part Number").Value),
                "description": safe(lambda: props.Item("Description").Value),
                "file": rdoc.FullFileName,
            }
        )
    return rows


@inventor_tool
def place_component(
    app,
    path: str,
    x: float = 0.0,
    y: float = 0.0,
    z: float = 0.0,
    rx: float = 0.0,
    ry: float = 0.0,
    rz: float = 0.0,
    grounded: bool = False,
    document: Optional[str] = None,
):
    """Place a part/sub-assembly file into an assembly at (x, y, z) mm, rotated rx, ry, rz degrees about the assembly X, Y, Z axes (applied in that order)."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    if not os.path.exists(path):
        raise InventorError(f"File not found: {path}")
    occ = doc.ComponentDefinition.Occurrences.Add(path, build_matrix(app, x, y, z, rx, ry, rz))
    if grounded:
        occ.Grounded = True
    return occurrence_summary(occ)


@inventor_tool
def transform_component(
    app,
    occurrence: str,
    x: float = 0.0,
    y: float = 0.0,
    z: float = 0.0,
    rx: float = 0.0,
    ry: float = 0.0,
    rz: float = 0.0,
    relative: bool = False,
    document: Optional[str] = None,
):
    """Move/rotate an occurrence. Absolute by default (sets its full placement); relative=True applies the move on top of the current placement. Constraints may pull it back on the next update."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    occ = find_occurrence(doc.ComponentDefinition, occurrence)
    if relative:
        m = occ.Transformation
        if rx or ry or rz:
            rot = build_matrix(app, 0, 0, 0, rx, ry, rz)
            m.TransformBy(rot)
        t = m.Translation
        tg = app.TransientGeometry
        m.SetTranslation(tg.CreateVector(t.X + to_cm(x), t.Y + to_cm(y), t.Z + to_cm(z)))
    else:
        m = build_matrix(app, x, y, z, rx, ry, rz)
    occ.Transformation = m
    return occurrence_summary(occ)


@inventor_tool(retry=True)
def set_component_state(
    app,
    occurrence: str,
    visible: Optional[bool] = None,
    suppressed: Optional[bool] = None,
    grounded: Optional[bool] = None,
    document: Optional[str] = None,
):
    """Show/hide, suppress/unsuppress, or ground/unground an occurrence. Omitted flags are left alone."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    occ = find_occurrence(doc.ComponentDefinition, occurrence)
    if suppressed is not None:
        if suppressed and not occ.Suppressed:
            occ.Suppress()
        elif not suppressed and occ.Suppressed:
            occ.Unsuppress()
    if visible is not None:
        occ.Visible = visible
    if grounded is not None:
        occ.Grounded = grounded
    return occurrence_summary(occ)


@inventor_tool(destructive=True)
def delete_component(app, occurrence: str, document: Optional[str] = None):
    """Remove an occurrence (and its constraints) from the assembly. The part file on disk is not deleted."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    occ = find_occurrence(doc.ComponentDefinition, occurrence)
    name = occ.Name
    occ.Delete()
    return {"deleted": name}


@inventor_tool(destructive=True)
def replace_component(app, occurrence: str, new_path: str, replace_all: bool = False, document: Optional[str] = None):
    """Swap an occurrence for a different file, keeping placement. replace_all swaps every instance of the same file."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    occ = find_occurrence(doc.ComponentDefinition, occurrence)
    occ.Replace(new_path, replace_all)
    return {"replaced": occurrence, "with": new_path, "all_instances": replace_all}


@inventor_tool(retry=True, read_only=True)
def list_constraints(app, document: Optional[str] = None):
    """Assembly constraints and joints: name, type, the two occurrences, suppressed, health."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    cd = doc.ComponentDefinition
    out = []
    for c in items(cd.Constraints):
        out.append(
            {
                "name": c.Name,
                "type": com_type(c),
                "occurrence_one": safe(lambda: c.OccurrenceOne.Name),
                "occurrence_two": safe(lambda: c.OccurrenceTwo.Name),
                "suppressed": safe(lambda: bool(c.Suppressed)),
                "health_status": safe(lambda: c.HealthStatus),
            }
        )
    for j in items(cd.Joints):
        out.append(
            {
                "name": j.Name,
                "type": com_type(j),
                "occurrence_one": safe(lambda: j.OccurrenceOne.Name),
                "occurrence_two": safe(lambda: j.OccurrenceTwo.Name),
                "suppressed": safe(lambda: bool(j.Suppressed)),
                "health_status": safe(lambda: j.HealthStatus),
            }
        )
    return out


@inventor_tool
def add_origin_constraint(
    app,
    kind: Literal["mate", "flush", "angle"],
    occurrence_one: str,
    entity_one: Literal["XY", "XZ", "YZ", "X", "Y", "Z"],
    occurrence_two: str,
    entity_two: Literal["XY", "XZ", "YZ", "X", "Y", "Z"],
    offset: float = 0.0,
    angle: float = 0.0,
    name: Optional[str] = None,
    document: Optional[str] = None,
):
    """Constrain two components by their origin planes/axes (robust, no face picking). Use occurrence 'root' for the assembly's own origin. Mate on axes makes them coaxial. offset in mm, angle in degrees."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    cd = doc.ComponentDefinition
    e1 = origin_entity(app, cd, occurrence_one, entity_one)
    e2 = origin_entity(app, cd, occurrence_two, entity_two)
    cons = cd.Constraints
    if kind == "mate":
        c = cons.AddMateConstraint(e1, e2, to_cm(offset), K_NO_INFERENCE, K_NO_INFERENCE)
    elif kind == "flush":
        c = cons.AddFlushConstraint(e1, e2, to_cm(offset))
    else:
        c = cons.AddAngleConstraint(e1, e2, math.radians(angle))
    if name:
        c.Name = name
    doc.Update()
    return {"constraint": c.Name, "type": com_type(c), "health_status": safe(lambda: c.HealthStatus)}


@inventor_tool
def edit_constraint(
    app,
    name: str,
    offset: Optional[float] = None,
    angle: Optional[float] = None,
    suppressed: Optional[bool] = None,
    delete: bool = False,
    document: Optional[str] = None,
):
    """Change a constraint's offset (mm) or angle (deg), suppress/unsuppress it, or delete it. Also works on joints: angle sets a rotational joint's position, offset its gap."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    cd = doc.ComponentDefinition
    c = safe(lambda: cd.Constraints.Item(name))
    if c is None:
        j = safe(lambda: cd.Joints.Item(name))
        if j is None:
            raise InventorError(f"No constraint or joint named '{name}'. Use list_constraints.")
        if delete:
            j.Delete()
            doc.Update()
            return {"deleted": name}
        if offset is not None:
            j.Definition.Gap.Expression = f"{offset} mm"
        if angle is not None:
            j.Definition.AngularPosition.Expression = f"{angle} deg"
        if suppressed is not None:
            j.Suppressed = suppressed
        doc.Update()
        return {"joint": j.Name, "suppressed": bool(j.Suppressed), "health_status": safe(lambda: j.HealthStatus)}
    if delete:
        c.Delete()
        doc.Update()
        return {"deleted": name}
    if offset is not None:
        c.Offset.Expression = f"{offset} mm"
    if angle is not None:
        c.Angle.Expression = f"{angle} deg"
    if suppressed is not None:
        c.Suppressed = suppressed
    doc.Update()
    return {"constraint": c.Name, "suppressed": bool(c.Suppressed), "health_status": safe(lambda: c.HealthStatus)}


@inventor_tool
def add_joint(
    app,
    kind: Literal["rigid", "rotational", "slider", "cylindrical", "planar", "ball"],
    occurrence_one: Optional[str] = None,
    near_one_mm: Optional[list[float]] = None,
    pick_one: Literal["circle", "plane", "origin"] = "circle",
    occurrence_two: Optional[str] = None,
    near_two_mm: Optional[list[float]] = None,
    pick_two: Literal["circle", "plane", "origin"] = "circle",
    tolerance_mm: float = 5.0,
    flip: bool = False,
    flip_alignment: bool = False,
    gap_mm: Optional[float] = None,
    angle_deg: Optional[float] = None,
    angle_limits_deg: Optional[list[float]] = None,
    linear_limits_mm: Optional[list[float]] = None,
    name: Optional[str] = None,
    document: Optional[str] = None,
):
    """Create an assembly joint, like Inventor's Joint dialog: occurrence ONE moves onto occurrence TWO, origins snap together (circles at their center, planar faces at their center).
Two ways to pick geometry:
 * selection: omit both occurrences; uses the 2 items the user selected in Inventor (first pick moves).
 * hints: give both occurrence paths (a PART, e.g. 'Drive:1/Motor:1') and near_*_mm, an approximate [x,y,z] in assembly mm; pick='circle' snaps to the nearest hole/shaft edge, 'plane' to the nearest flat face, 'origin' uses the part's origin point (no near needed). Get coordinates from get_selection or find_geometry.
Options: flip (reverse the joint direction), flip_alignment, gap_mm, angle_deg (rotational/cylindrical position), angle_limits_deg [start,end], linear_limits_mm [start,end] (slider/cylindrical). Use capture_view afterwards; edit_constraint suppresses or deletes joints."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    return joints.create_joint(
        app, doc, find_occurrence, kind,
        occurrence_one=occurrence_one, near_one_mm=near_one_mm, pick_one=pick_one,
        occurrence_two=occurrence_two, near_two_mm=near_two_mm, pick_two=pick_two,
        tolerance_mm=tolerance_mm, flip=flip, flip_alignment=flip_alignment,
        gap_mm=gap_mm, angle_deg=angle_deg, angle_limits_deg=angle_limits_deg,
        linear_limits_mm=linear_limits_mm, name=name,
    )


@inventor_tool(retry=True, read_only=True)
def find_geometry(
    app,
    occurrence: str,
    near_mm: list[float],
    pick: Literal["circle", "plane"] = "circle",
    tolerance_mm: float = 5.0,
    document: Optional[str] = None,
):
    """Preview what add_joint's hint mode would snap to: the circular edge (pick='circle') or planar face ('plane') on a part occurrence nearest near_mm ([x,y,z] assembly mm). Returns center/radius/axis or center/normal in assembly mm. Changes nothing."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    cd = doc.ComponentDefinition
    entity, occ = joints.locate(app, find_occurrence, cd, occurrence, near_mm, pick, tolerance_mm)
    return joints.describe(joints.proxy(occ, entity))


@inventor_tool(retry=True, read_only=True)
def check_interference(app, occurrences: Optional[list[str]] = None, document: Optional[str] = None):
    """Find interfering (overlapping) components. Checks the listed occurrences against each other, or every top-level occurrence if omitted."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    cd = doc.ComponentDefinition
    coll = app.TransientObjects.CreateObjectCollection()
    if occurrences:
        for path in occurrences:
            coll.Add(find_occurrence(cd, path))
    else:
        for occ in items(cd.Occurrences):
            if not occ.Suppressed:
                coll.Add(occ)
    results = cd.AnalyzeInterference(coll)
    out = []
    for r in items(results):
        out.append(
            {
                "one": safe(lambda: r.OccurrenceOne.Name),
                "two": safe(lambda: r.OccurrenceTwo.Name),
                "volume_mm3": safe(lambda: round(r.Volume * 1000.0, 4)),
                "centroid_mm": safe(lambda: point_mm(r.Centroid)),
            }
        )
    return {"interferences": len(out), "results": out}


# ---------------------------------------------------------------------------
# lightening pockets
# ---------------------------------------------------------------------------
SHAPER_ID = "{92ED01A1-D11A-48AB-8AC5-AFBDB551466E}"


def _shaper(app):
    """The Shaper add-in's automation object when Shaper is loaded and has the in-process pocket
    tools (reading a plate there skips thousands of cross-process COM calls), else None."""
    try:
        addin = app.ApplicationAddIns.ItemById(SHAPER_ID)
        if not addin.Activated:
            return None
        auto = addin.Automation
        _ = auto.Version   # older Shaper builds don't have the MCP entry points (late binding reads it as a property)
        return auto
    except Exception:
        return None


def _shaper_json(text: str):
    r = json.loads(text)
    if isinstance(r, dict) and "error" in r:
        raise InventorError(r["error"])
    return r


def _plan_in_shaper(auto, doc, opts: dict):
    from . import pocketing

    plan_id = _shaper_json(auto.PlanPockets(doc.FullFileName, json.dumps(opts)))["plan_id"]
    deadline = time.time() + 600
    while not (text := auto.PocketPlan(plan_id)):   # the layout runs on a worker thread in Inventor
        if time.time() > deadline:
            raise InventorError("Planning took over 10 minutes; try larger cell_sizes_mm.")
        time.sleep(0.25)
    stats = _shaper_json(text)
    with open(stats.pop("preview_png"), "rb") as f:
        png = f.read()
    pocketing.PLANS[plan_id] = {"path": doc.FullFileName, "match": opts.get("match_path"), "shaper": True, "stats": stats, "created": time.time()}
    return [json.dumps(stats, indent=1), Image(data=png, format="png")]


@inventor_tool
def plan_lightening_pockets(
    app,
    part: str,
    style: Literal["uniform", "spokes"] = "uniform",
    web_mm: Optional[float] = None,
    edge_margin_mm: Optional[float] = None,
    hole_margin_mm: Optional[float] = None,
    large_opening_margin_mm: float = 15.0,
    corner_radius_mm: Optional[float] = None,
    min_pocket_width_mm: Optional[float] = None,
    min_pocket_area_mm2: Optional[float] = None,
    cell_sizes_mm: Optional[list[float]] = None,
    truss_angle_deg: Optional[float] = None,
    match_part: Optional[str] = None,
    look: int = 1,
    openness: Optional[float] = None,
    stiffness: Optional[dict[str, Any]] = None,
):
    """Plan lightening pockets for a flat plate and return a preview image plus stats (mass saved, pocket count). Changes nothing. part: part name/path, or occurrence in the active assembly ('Turret_Plate:1'). style 'uniform' (default): an even triangular truss with constant-width webs; pockets that hit a hole's keep-out are trimmed with a straight edge, so every hole sits in a solid pad. style 'spokes': ribs run from hole to hole and meet in pairs at the plate's edge, like the team's hand-pocketed 2026 shooter sideplates; picked for looks, takes a few seconds, needs the Shaper add-in. Only for 'spokes': look picks one of up to 4 different layouts (1 = best; looks_available in the result), match_part is a second plate (e.g. the other sideplate, mirrored or not) that gets the same ribs in the same plan, openness runs from 0 (tight zigzag) to 1 (few large pockets), by default set by the plate's width. Only for 'uniform': cell_sizes_mm, and truss_angle_deg to pin the truss rotation (0 = triangles with a horizontal edge, 30 = pointing sideways). Sizes left out use the style's own: uniform web 6, edge 6, holes 8, corner radius 3.2 (suits a 1/4" bit), min width 12, min area 200; spokes web 7.62, edge 5.08, holes 5.08, corner radius 2.2 (needs a bit of 4 mm or less), min width 5, min area 30. Large openings (e.g. bearing tracks) get large_opening_margin_mm. Corners become real Inventor fillets. Only for 'uniform', off by default: stiffness ({} for the defaults) also estimates how far the plate deflects at its mounting holes (holes smaller than 5000 mm^2) in a Monte Carlo load run, for the best few layouts and the plain plate: mean, p95 and worst deflection of the loaded hole, and with limit_mm the chance of going past it. Keys: load_n (50), load_sd (0.3, fraction of load_n), direction ('any', 'normal' or 'in_plane'), load_holes and support_holes (indices into mounting_holes in the result; default all, a hole is never held while it is loaded), limit_mm, max_exceed (0.05: with limit_mm, the pick is the best layout that goes past it in at most this share of cases), E_mpa (68900), thickness_tol_mm (0.13), web_tol_mm (0.1), samples (2000), element_mm (2.5), finalists (6). Takes 10-60 s and always runs in this server, not Shaper. Apply with apply_lightening_pockets(plan_id)."""
    from . import pocketing

    doc = resolve_document(app, part, (K_PART,))
    if stiffness is not None and style != "uniform":
        raise InventorError("The stiffness check only works with style 'uniform' for now.")
    # the add-in opens parts by path; the stiffness check is only in the Python planner so far
    auto = _shaper(app) if doc.FullFileName and stiffness is None else None
    opts = {
        "web_mm": web_mm, "edge_margin_mm": edge_margin_mm, "hole_margin_mm": hole_margin_mm,
        "large_opening_margin_mm": large_opening_margin_mm, "corner_radius_mm": corner_radius_mm,
        "min_pocket_width_mm": min_pocket_width_mm, "min_pocket_area_mm2": min_pocket_area_mm2,
        "style": style, "cell_sizes_mm": cell_sizes_mm, "truss_angle_deg": truss_angle_deg}
    if style == "spokes":
        if auto is None:
            raise InventorError("Style 'spokes' is planned by the Shaper add-in: save the part and make sure Shaper is loaded, or use style 'uniform'.")
        opts |= {"look": look, "openness": openness}
        if match_part is not None:
            mate = resolve_document(app, match_part, (K_PART,))
            if not mate.FullFileName:
                raise InventorError(f"Save {mate.DisplayName} first.")
            opts["match_path"] = mate.FullFileName
    elif match_part is not None or look != 1 or openness is not None:
        raise InventorError("match_part, look and openness only work with style 'spokes'.")
    if style == "uniform" and (corner_radius_mm or 3.2) * 2 > (min_pocket_width_mm or 12.0):
        raise InventorError("min_pocket_width_mm must be at least twice corner_radius_mm.")
    if auto is not None:
        return _plan_in_shaper(auto, doc, {k: v for k, v in opts.items() if v is not None})
    pocketing.require_shapely()
    given = {"web": web_mm, "edge_margin": edge_margin_mm, "hole_margin": hole_margin_mm, "corner_radius": corner_radius_mm,
             "min_width": min_pocket_width_mm, "min_area": min_pocket_area_mm2,
             "cell_sizes": list(cell_sizes_mm) if cell_sizes_mm else None,
             "angles": [truss_angle_deg] if truss_angle_deg is not None else None}
    settings = pocketing.PocketSettings(opening_margin=large_opening_margin_mm, **{k: v for k, v in given.items() if v is not None})
    st = None
    if stiffness is not None:
        names = {"load_n": "load", "load_sd": "load_sd", "direction": "direction", "load_holes": "load_holes",
                 "support_holes": "support_holes", "limit_mm": "limit", "max_exceed": "max_exceed", "E_mpa": "E",
                 "thickness_tol_mm": "thickness_tol", "web_tol_mm": "web_tol", "samples": "samples",
                 "element_mm": "element", "finalists": "finalists"}
        if bad := sorted(set(stiffness) - set(names)):
            raise InventorError(f"Unknown stiffness keys {bad}; use {sorted(names)}.")
        if stiffness.get("direction", "any") not in ("any", "normal", "in_plane"):
            raise InventorError("stiffness direction must be 'any', 'normal' or 'in_plane'.")
        st = pocketing.StiffnessSettings(**{names[k]: v for k, v in stiffness.items()})
    try:
        r = pocketing.plan(app, doc, settings, stiffness=st)
    except ValueError as exc:   # stiffness check can't run on this plate (e.g. one mounting hole)
        if st is None:
            raise
        raise InventorError(str(exc)) from exc
    return [json.dumps(r["stats"], indent=1), Image(data=r["png"], format="png")]


@inventor_tool(destructive=True)
def apply_lightening_pockets(app, plan_id: str, replace_existing: bool = True):
    """Cut a planned set of lightening pockets (from plan_lightening_pockets) into the part: one through-cut feature 'Lightening Pockets' plus fillet feature(s) 'Pocket Fillets'. Existing pockets from an earlier run are replaced only after the new ones succeed; on any failure the part is left as it was. Reports mass before/after against the plan. A plan with match_part cuts both plates (matched_plate in the result). The pocket sketch is intentionally left undimensioned (team rule: pockets are regenerated, not hand-edited). Does not save."""
    from . import pocketing

    plan = pocketing.PLANS.get(plan_id)
    if plan is None:
        raise InventorError(f"No plan '{plan_id}' (plans are lost when the server restarts). Plan again.")
    if plan.get("shaper"):
        auto = _shaper(app)
        if auto is None:
            raise InventorError("The Shaper add-in that made this plan isn't loaded any more. Plan again.")
        if not replace_existing:   # Shaper always replaces
            for path in filter(None, (plan["path"], plan.get("match"))):
                cd = resolve_document(app, path, (K_PART,)).ComponentDefinition
                if existing := pocketing._existing_pocket_features(cd):
                    raise InventorError(f"{os.path.basename(path)} already has {[f.Name for f in existing]}; pass replace_existing=True to replace them.")
        return _shaper_json(auto.ApplyPockets(plan_id))
    previous = app.ActiveDocument
    doc = open_for_edit(app, resolve_document(app, plan["path"], (K_PART,)))
    try:
        return pocketing.apply(app, doc, plan_id, replace_existing=replace_existing)
    finally:
        if previous is not None:
            safe(lambda: previous.Activate())


@inventor_tool(destructive=True)
def remove_lightening_pockets(app, part: str):
    """Delete lightening pockets made by apply_lightening_pockets (pocket cut, its fillets and sketch) from a part. Does not save."""
    from . import pocketing

    previous = app.ActiveDocument
    doc = resolve_document(app, part, (K_PART,))
    auto = _shaper(app) if doc.FullFileName else None
    if auto is not None:   # one undo step, as in the Shaper panel
        removed = _shaper_json(auto.RemovePockets(doc.FullFileName))
        return {"part": doc.DisplayName, "removed": removed, "mass_g": round(doc.ComponentDefinition.MassProperties.Mass * 1000, 1)}
    doc = open_for_edit(app, doc)
    try:
        removed = pocketing.remove_pockets(doc)
        cd = doc.ComponentDefinition
        return {"part": doc.DisplayName, "removed": removed, "mass_g": round(cd.MassProperties.Mass * 1000, 1)}
    finally:
        if previous is not None:
            safe(lambda: previous.Activate())


# ---------------------------------------------------------------------------
# Shaper's own tools: auto-assembly, part search, hole cards, sizes, check (there is no Python version)
# ---------------------------------------------------------------------------
def _shaper_call(app, entry: str, *args):
    """Shaper's answer from one of its entry points."""
    auto = _shaper(app)
    if auto is None:
        raise InventorError(
            "This needs the Shaper add-in, and it isn't loaded in Inventor (or is a very old build). "
            "Close Inventor, run `inventor-mcp install`, and start Inventor again. If it's already installed, "
            "check that Shaper is loaded in Inventor's Add-In Manager.")
    try:
        answer = getattr(auto, entry)
    except AttributeError:
        raise InventorError(
            "The Shaper add-in in Inventor is an older build without this tool. "
            "Update this package, close Inventor, run `inventor-mcp install`, and start Inventor again.") from None
    # late binding reads a method without arguments as a property, so it may have answered already
    return _shaper_json(answer(*args) if callable(answer) else answer)


# Not read_only: the assembly isn't touched, but previews can write new part files (a cut shaft, a Content
# Center screw), some into the CAD library.
@inventor_tool(retry=True)
def plan_auto_assembly(app, tapped_standoffs: bool = False):
    """Work out the bearings, shafts, bolts, spacers, belts, gears and motors that belong in the active assembly's lined-up holes, pitch circles and motor mounts (needs the Shaper add-in). Inserts nothing and leaves the assembly unchanged; it may create part files the plan needs, such as a shaft cut to length. Returns a plan_id and one line per insert: index, kind, title, note, used_by_default, parts (how many it adds) and error (why it can't be made). ALWAYS show the user the plan first: what would go in, what doesn't fit and why, and any ⚠ in the notes. Then wait for their OK before calling apply_auto_assembly; never apply in the same turn as planning. Only the newest plan can be applied.
Screws go straight into holes that are already tapped (a tapped Hole feature, or a plain hole at the tap drill size of the screw through the other plate), with no nut. tapped_standoffs=True: where two plates have a gap between them, use a standoff tapped at both ends and a screw from outside each plate, instead of a through bolt, nut and spacer; pass it when the user wants tapped connections or fewer nuts. Plates that touch are still bolted unless one is tapped: add_holes(tapped=...) does that, but it changes the part everywhere it's used, so ask first."""
    return _shaper_call(app, "PlanAutoStandoffs" if tapped_standoffs else "PlanAuto")


# destructive isn't quite true (it only adds), but it keeps clients asking: nothing goes in without the user's OK
@inventor_tool(destructive=True)
def apply_auto_assembly(app, plan_id: str, lines: Optional[list[int]] = None):
    """Insert a plan from plan_auto_assembly into the active assembly, as one undo step. Call this only after the user has seen that plan and agreed to it. lines: the line indexes to insert, when the user wants only some (default: every line with used_by_default). Lines can depend on each other: motor screws go with their motor, and shaft spacers leave room for the planned pulleys and gears. Refused if the assembly changed since planning, another one is active, or the plan was already applied: plan again and show the user the new plan. Closes Shaper's card if it's open. Returns what was inserted, what failed and why, what was left out, and overlaps; tell the user about all of them. Does not save the assembly; generated parts are copied to a 'Hardware' folder beside it."""
    return _shaper_call(app, "ApplyAuto", plan_id, json.dumps(lines))


@inventor_tool(retry=True, read_only=True)
def search_parts(app, query: str, kind: str = "", limit: int = 20):
    """Search the team's CAD library through the Shaper add-in: vendor parts (goBILDA, REV, WCP, ...) by name, size or part number, in any spelling ('1/2 hex bearing', '36 tooth gt2 pulley', 'm4x10 screw', 'REV-21-1650'), best match first. kind narrows it: bearing, shaft, pulley, gear, sprocket, motor, screw, nut, spacer, standoff, wheel, ... closest_only means nothing matched every word, so these are the nearest; say so. Each part has a title, sku, vendor, kind and file path. To put one in the assembly: insert_part for a bearing (part=sku or path) or anything else that goes in a hole, place_component(path) for the rest. Changes nothing."""
    return _shaper_call(app, "SearchParts", query, kind.strip().lower(), max(1, min(limit, 100)))


# destructive for the same reason as apply_auto_assembly
@inventor_tool(destructive=True)
def insert_part(
    app,
    holes: Optional[list[dict[str, Any]]] = None,
    kind: Optional[Literal["bolt", "bearing", "shaft", "belt"]] = None,
    part: Optional[str] = None,
    options: Optional[dict[str, str]] = None,
    tolerance_mm: float = 5.0,
):
    """Put hardware in one or two holes of the active assembly, sized, seated and constrained by the Shaper add-in as if the user had clicked them. One undo step; doesn't save.
holes: one or two {'occurrence': 'Plate:1', 'near_mm': [x,y,z]} (assembly mm, a point on or near the hole's edge; snaps as find_geometry does); omit to use the hole edges the user has selected.
One hole: a bolt (with nut) through that part, or a bearing. Two holes on one axis: a bolt through the whole stack or a shaft between them; pick the edges on the stack's two OUTER faces. The first hole gets the bolt's head. Two parallel holes: a belt with a pulley on each.
kind: which of those to insert. Without it nothing goes in: you get what fits, each with its title, note, error and options (every setting's value and choices). Look first unless the user was specific.
options: settings to change, by the names and choices listed, e.g. {'Length': '16 mm', 'Head': 'Button', 'Nut': 'None'} ('Nut': 'Tapped standoff' where a gap between two plates allows one) or {'Type': 'HTD 5mm', 'A': '18T', 'B': '36T'}. part: a certain bearing, by sku or path from search_parts.
Looking creates no files; inserting can create the part files it needs (a new screw size, a generated pulley or shaft). For a whole assembly's holes at once use plan_auto_assembly. Returns what went in, parts_added and overlaps (tell the user about any), and the holes it used."""
    if holes is not None and len(holes) not in (1, 2):
        raise InventorError("Give one or two holes, or leave holes out to use the user's selection.")
    edges = []
    if holes:
        doc = require(safe(lambda: app.ActiveEditDocument) or find_document(app, None), K_ASSEMBLY)   # the one Shaper works in
        for h in holes:
            if not h.get("occurrence") or not h.get("near_mm"):
                raise InventorError("Each hole needs 'occurrence' and 'near_mm'.")
            entity, occ = joints.locate(app, find_occurrence, doc.ComponentDefinition, h["occurrence"], h["near_mm"], "circle", tolerance_mm)
            edges.append(joints.proxy(occ, entity))
    first, second = (edges + [None, None])[:2]
    result = _shaper_call(app, "InsertPart", first, second, json.dumps({"kind": kind, "part": part, "options": options}))
    return {**result, "holes": [joints.describe(e) for e in edges]} if edges else result


@inventor_tool(retry=True, read_only=True)
def size_drive(app, teeth_a: int, teeth_b: int, center_mm: Optional[float] = None, drive: str = ""):
    """Size a belt, chain or gear pair with Shaper's calculator. For belts and chains: the next shorter and longer one for this center distance, with the exact center each needs and how far that moves it (change_mm). For gears: the center distance. drive: 'GT2 3mm', 'GT2 2mm', 'HTD 3mm', 'HTD 5mm', '#25', '#35', '20 DP', '32 DP', 'Module 0.8', 'Module 1' or 'Module 1.5'; leave it out to compare all. center_mm is needed for belts and chains. Sizes come from the pitch: check that the belt is sold before relying on it. Changes nothing."""
    return _shaper_call(app, "SizeDrive", float(center_mm or 0), teeth_a, teeth_b, drive.strip())


@inventor_tool(retry=True, read_only=True)
def check_hardware(app):
    """Shaper's check of the active assembly: constraints and joints that are broken, and screws and nuts held by none. Looks at the top level only, not inside sub-assemblies. Use check_interference for parts that overlap. Changes nothing."""
    return _shaper_call(app, "CheckHardware")


# ---------------------------------------------------------------------------
# export
# ---------------------------------------------------------------------------
@inventor_tool(destructive=True)   # overwrites path if it exists
def export_document(app, path: str, document: Optional[str] = None):
    """Export a copy by file extension: .stp/.step, .igs/.iges, .sat, .stl, .obj (parts/assemblies); .pdf, .dwg, .dxf (drawings); .bmp/.png/.jpg (image). The open document is unchanged."""
    doc = find_document(app, document)
    ext = os.path.splitext(path)[1].lower()
    before = os.path.getmtime(path) if os.path.exists(path) else None
    if ext in (".png", ".jpg", ".jpeg", ".bmp"):
        previous = app.ActiveDocument
        try:
            doc.Activate()
            app.ActiveView.SaveAsBitmap(path, 1920, 1080)
        finally:
            if previous is not None:
                safe(lambda: previous.Activate())
    else:
        doc.SaveAs(path, True)  # SaveCopyAs=True: picks the translator from the extension
    if not os.path.exists(path) or (before is not None and os.path.getmtime(path) == before):
        raise InventorError(f"Inventor reported success but {path} was not written.")
    return {"exported": path, "bytes": os.path.getsize(path)}


@inventor_tool
def export_robot(
    app,
    target: Literal["blender", "advantagescope"],
    mechanisms: Optional[list[dict[str, Any]]] = None,
    name: Optional[str] = None,
    ftc: bool = True,
    remove_hidden: bool = True,
    origin_mm: Optional[list[float]] = None,
    overwrite: bool = False,
    document: Optional[str] = None,
):
    """Export an assembly for Blender (a .blend with one bone per mechanism, plus a .glb, in Documents\\InventorMCP\\<assembly>) or AdvantageScope (a robot in its assets folder, one component per mechanism). Leaves out parts that can't be seen from outside; the assembly itself isn't changed.
mechanisms: what moves. Without it nothing is written: you get suggestions (subassemblies and jointed parts that look like they move). Show the user those worth rigging and ask, unless they already said; [] exports it all as one rigid piece. Each is {'name': 'Arm', 'parts': ['Arm_ASM:1', 'Sub:1/Shaft:2']}: a subassembly brings everything in it, and one inside another mechanism's subassembly becomes its child. Optional: 'kind' ('rotational' or 'slider'), 'axis' (a work axis's name, 'x', 'y', 'z' or a direction [x,y,z] in assembly axes), 'point_mm' (a point on the axis, assembly mm), 'limits' ([min, max] degrees or mm from where it is now), 'parent' (another mechanism's name). Without 'axis', the pivot comes from the mechanism's own work axis or its constraints; a direction without 'point_mm' goes through the middle of its parts, which suits wheels and rollers, not arms. Tell the user each pivot_from.
ftc: false for an FRC robot (AdvantageScope lists a robot only on its own kind of field). origin_mm: the robot's centre on the floor in assembly mm (default: the middle of everything, at the lowest point); give the drivetrain's centre if something sticks out to one side."""
    from . import robot_export

    doc = require(find_document(app, document), K_ASSEMBLY)
    was, app.SilentOperation = app.SilentOperation, True  # else a missing file (an old stress result) waits in a dialog
    try:
        if mechanisms is None:
            return {"exported": False, "suggestions": robot_export.suggest_mechanisms(doc),
                    "next": "Call again with mechanisms (or [] for none)."}
        return robot_export.export(app, doc, find_occurrence, target, mechanisms, name, ftc, remove_hidden, origin_mm, overwrite)
    finally:
        app.SilentOperation = was


# ---------------------------------------------------------------------------
# build docs: thumbnails, subassemblies, exploded views, parts panels
# (all drawing happens in a hidden scratch assembly closed unsaved)
# ---------------------------------------------------------------------------
def _docs_out(ad: Any, asm_doc: Any, name: str, suffix: str) -> str:
    return os.path.join(ad.default_out_dir(asm_doc), f"{ad.slug(name)}{suffix}.png")


@inventor_tool
def render_part_thumbnails(app, document: Optional[str] = None, size_px: int = 400):
    """One clean thumbnail per parts-only BOM row of an assembly, plus the row data (item, quantity, part number, description, vendor, material, file, image path). Rendered in a hidden scratch assembly; the user's documents are not touched. Images go to Documents\\InventorMCP\\<assembly>\\thumbnails."""
    from . import assembly_docs as ad

    doc = require(find_document(app, document), K_ASSEMBLY)
    return ad.part_thumbnails(app, doc, size=size_px)


@inventor_tool(retry=True)
def find_subassemblies(app, document: Optional[str] = None, resolution: float = 1.0, min_parts: int = 3):
    """Suggest bench-buildable groups from the assembly's constraint/joint graph. Returns groups (name, occurrences, pieces), final_assembly parts (shafts, belts and anything joining groups), existing_subassemblies and unresolved references. resolution < 1 gives fewer, bigger groups; > 1 more, smaller ones. Read-only."""
    from . import assembly_docs as ad

    doc = require(find_document(app, document), K_ASSEMBLY)
    return ad.find_groups(app, doc, resolution=resolution, min_parts=min_parts)


@inventor_tool
def render_parts_panel(
    app,
    occurrences: list[str],
    name: str,
    labels: Optional[dict[str, str]] = None,
    title: str = "You need",
    columns: int = 6,
    document: Optional[str] = None,
):
    """LEGO-style "You need" panel for a group: a picture, count and short label for every distinct part in `occurrences` (top-level occurrence names). labels maps file name or occurrence name to a label; use '\\n' for a second line. Fasteners are labelled automatically. Saved as Documents\\InventorMCP\\<assembly>\\<name>_parts.png."""
    from . import assembly_docs as ad

    doc = require(find_document(app, document), K_ASSEMBLY)
    return ad.parts_panel(app, doc, occurrences, _docs_out(ad, doc, name, "_parts"),
                          labels=labels, title=title, columns=columns)


@inventor_tool
def render_exploded_view(
    app,
    occurrences: list[str],
    name: str,
    axis: Literal["auto", "x", "y", "z"] = "auto",
    gap_mm: float = 20.0,
    also_assembled: bool = True,
    guide_lines: bool = True,
    orientation: str = "iso_top_right",
    document: Optional[str] = None,
):
    """Exploded view of a group with orange guide lines, plus (also_assembled) the same parts assembled. Rendered in a hidden scratch assembly; nothing in the user's documents moves. If the explode axis looks wrong, retry with axis='x'|'y'|'z'; if crowded, raise gap_mm. orientation: iso_top_right, iso_top_left, front, top, right, ... Saved as Documents\\InventorMCP\\<assembly>\\<name>_exploded.png and _assembled.png."""
    from . import assembly_docs as ad

    doc = require(find_document(app, document), K_ASSEMBLY)
    return ad.exploded_view(
        app, doc, occurrences, _docs_out(ad, doc, name, "_exploded"),
        axis=axis, gap_mm=gap_mm, trails=guide_lines,
        assembled_path=_docs_out(ad, doc, name, "_assembled") if also_assembled else None,
        orientation=orientation,
    )


@inventor_tool
def render_group_explode(
    app,
    groups: list[dict[str, Any]],
    name: str = "final_assembly",
    spread: float = 1.0,
    guide_lines: bool = True,
    orientation: str = "iso_top_right",
    document: Optional[str] = None,
):
    """Whole assembly with each group pulled out as one block, for the final-assembly step. groups: [{"occurrences": [...], "offset_mm": [x, y, z] (optional)}]. Parts not in any group stay in place, so leave final-assembly parts out of groups. Raise spread or set offset_mm if blocks overlap. Saved as Documents\\InventorMCP\\<assembly>\\<name>_groups.png."""
    from . import assembly_docs as ad

    doc = require(find_document(app, document), K_ASSEMBLY)
    return ad.group_exploded_view(app, doc, groups, _docs_out(ad, doc, name, "_groups"),
                                  spread=spread, trails=guide_lines, orientation=orientation)


# ---------------------------------------------------------------------------
# structured modeling tools (modeling.py): what scripts used to do, without code
# ---------------------------------------------------------------------------
PlaneRef = Union[str, dict[str, Any]]
AxisRef = Union[str, dict[str, Any]]


def _edit_part(app, part):
    """The part to edit, opened in its own window (like editing in the UI)."""
    return open_for_edit(app, resolve_document(app, part, (K_PART,)))


@inventor_tool
def create_sketch(
    app,
    plane: PlaneRef,
    entities: list[dict[str, Any]],
    constraints: Optional[list[dict[str, Any]]] = None,
    name: Optional[str] = None,
    auto_constraints: bool = True,
    data_driven: bool = False,
    part: Optional[str] = None,
):
    """Create a sketch from geometry data (no code). All mm.
plane: 'XY'|'XZ'|'YZ', a work plane name, {'face_near_mm': [x,y,z]} (planar face nearest that model point), or {'offset_from': 'XY', 'offset_mm': 20} (adds a work plane).
entities (draw at the real coordinates; points are [x,y] sketch mm or [x,y,z] model mm, which is easiest on faces):
 {'type':'line','start':p,'end':p} | {'type':'circle','center':p,'diameter':d} | {'type':'arc','start':p,'through':p,'end':p} (three-point, unambiguous; preferred) or {'type':'arc','center':p,'start':p,'end':p,'ccw':true} (ccw is in sketch axes, which may be flipped relative to the model) | {'type':'spline','points':[p,...]} (fit points) | {'type':'rectangle','corner':p,'opposite':p} or {'type':'rectangle','center':p,'width':w,'height':h} | {'type':'polygon','points':[p,...]} (closed) | {'type':'slot','start':p,'end':p,'width':w} | {'type':'point','at':p}.
Coincident endpoints are joined automatically; geometry at the origin is built on the projected origin point. auto_constraints adds horizontal/vertical to axis-aligned lines and tangency to slots.
constraints (refs: 'origin', 'e0' = first input entity, 'e0.start'/'.end'/'.center', rectangle 'e0.bottom'/'top'/'left'/'right' and corners 'e0.bottom_left'..., slot 'e1.c1'/'e1.c2'; or Inventor numbering 'line3', 'circle1.center', 'arc2'):
 {'type':'distance','a':ref,'b':ref,'orientation':'horizontal'|'vertical'|'aligned','value'?} | {'type':'length','entity':line} | {'type':'diameter'|'radius','entity':circle_or_arc} | {'type':'angle','a':line,'b':line} | {'type':'horizontal'|'vertical','entity':line} | {'type':'parallel'|'perpendicular'|'collinear'|'equal'|'tangent'|'concentric'|'coincident'|'midpoint'|'horizontal_align'|'vertical_align','a':ref,'b':ref}.
'value' is a number (mm/deg) or an expression with units ('6 in', '3 * 8 mm', 'Pitch * 2'); omit it to keep the drawn size. Dimension from design intent (mating holes from each other plus one location; goBILDA holes in 8 mm pitch multiples; the origin only where it means something). Returns status (aim for fully_constrained), entity refs and the sketch axes in model space. data_driven=true marks geometry computed from data (a simulation, fitted points, many loft sections): it's exempt from dimensioning. part: part name/path or occurrence; default active document."""
    doc = _edit_part(app, part)
    return modeling.create_sketch(app, doc, plane, entities, constraints, name, auto_constraints, data_driven)


@inventor_tool
def constrain_sketch(app, sketch: str, constraints: list[dict[str, Any]], part: Optional[str] = None):
    """Add dimensions/geometric constraints to an existing sketch, same spec as create_sketch's constraints, with refs 'origin', 'line3', 'circle1.center', 'arc2.start', 'point4' (see describe_sketch). Reports constraint status; failed items are listed and the rest are kept."""
    doc = _edit_part(app, part)
    return modeling.constrain_sketch(app, doc, sketch, constraints)


@inventor_tool(retry=True, read_only=True)
def describe_sketch(app, sketch: str, part: Optional[str] = None):
    """Every entity of a sketch with its ref (line3, circle1, arc2, point4), coordinates in sketch mm, projected/construction flags, its dimensions and constraint status. Changes nothing."""
    doc = resolve_document(app, part, (K_PART,))
    return modeling.describe_sketch(app, doc, sketch)


@inventor_tool
def extrude(
    app,
    sketch: str,
    distance_mm: Optional[Union[float, str]] = None,
    through_all: bool = False,
    direction: Literal["positive", "negative", "symmetric"] = "positive",
    operation: Literal["join", "cut", "intersect", "new_body"] = "join",
    profile_entities: Optional[list[str]] = None,
    taper_deg: Optional[float] = None,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Extrude a sketch's closed profiles (all of them, or the region bounded by profile_entities refs such as ['line1','line2','arc1','line3']) by distance_mm (a number in mm, or a string with a unit such as '1/4 in') or through_all. direction is relative to the sketch normal; check the result with capture_view or get_physical_properties."""
    doc = _edit_part(app, part)
    return modeling.extrude(app, doc, sketch, distance_mm, through_all, direction, operation, profile_entities, taper_deg, name)


@inventor_tool
def revolve(
    app,
    sketch: str,
    axis: AxisRef,
    angle_deg: Optional[float] = None,
    direction: Literal["positive", "negative", "symmetric"] = "positive",
    operation: Literal["join", "cut", "intersect", "new_body"] = "join",
    profile_entities: Optional[list[str]] = None,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Revolve a sketch profile about an axis: 'X'|'Y'|'Z', a work axis name, a line in the sketch ('line2'), or {'edge_near_mm': [x,y,z]}. Full 360 unless angle_deg is given."""
    doc = _edit_part(app, part)
    return modeling.revolve(app, doc, sketch, axis, angle_deg, direction, operation, profile_entities, name)


@inventor_tool
def create_sketch_3d(
    app,
    points_mm: list[list[float]],
    kind: Literal["spline", "polyline"] = "spline",
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """3D sketch through model-space points [[x,y,z],...] in mm: one smooth spline through all of them, or a polyline. Meant for computed paths (a simulated ball trajectory, a fitted curve) to use as a sweep path or guide rail. Data-driven, so it isn't dimensioned."""
    doc = _edit_part(app, part)
    return modeling.create_sketch_3d(app, doc, points_mm, kind, name)


@inventor_tool
def loft(
    app,
    sections: list[Union[str, dict[str, Any]]],
    operation: Literal["join", "cut", "intersect", "new_body"] = "join",
    closed: bool = False,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Loft through 2+ closed section sketches, in order: sketch names, or {'sketch': name, 'profile_entities': [refs]} to pick one region. Put sections on offset planes (create_sketch plane {'offset_from': 'XY', 'offset_mm': d}). Dimension a few meaningful sections (mouth, throat, exit) rather than many; sections computed from a simulation can be data_driven. Rails and centerlines aren't available through Inventor's API here: add sections, or use sweep with guide_rail."""
    doc = _edit_part(app, part)
    return modeling.loft(app, doc, sections, operation, closed, name)


@inventor_tool
def sweep(
    app,
    profile_sketch: str,
    path: Union[str, dict[str, Any]],
    operation: Literal["join", "cut", "intersect", "new_body"] = "join",
    guide_rail: Optional[Union[str, dict[str, Any]]] = None,
    taper_deg: Optional[float] = None,
    profile_entities: Optional[list[str]] = None,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Sweep a closed profile along a path. path and guide_rail: a sketch name (2D or 3D; its first curve, connected curves chain automatically) or {'sketch': name, 'entity': 'spline1'}. The profile's plane should be square to the path where the path starts. guide_rail scales the profile to follow a second curve (a flared funnel or tapering channel); taper_deg tapers it uniformly."""
    doc = _edit_part(app, part)
    return modeling.sweep(app, doc, profile_sketch, path, operation, guide_rail, taper_deg, profile_entities, name)


@inventor_tool
def add_holes(
    app,
    plane: PlaneRef,
    diameter_mm: Optional[Union[float, str]] = None,
    points_mm: Optional[list[list[float]]] = None,
    grid: Optional[dict[str, Any]] = None,
    through_all: bool = True,
    depth_mm: Optional[Union[float, str]] = None,
    direction: Optional[Literal["positive", "negative"]] = None,
    counterbore: Optional[dict[str, Any]] = None,
    countersink: Optional[dict[str, Any]] = None,
    tapped: Optional[dict[str, Any]] = None,
    flat_bottom: bool = False,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Hole feature at points on a plane or face (same plane forms as create_sketch; {'face_near_mm': [x,y,z]} for a face). Points: points_mm ([x,y] sketch mm or [x,y,z] model mm) and/or grid {'anchor_mm': p, 'pitch': '0.5 in' or 8, 'cells': [[0,0],[3,0],[0,2]]} (cell offsets in pitch multiples from the anchor; dimensions become '3 * 0.5 in' / '3 * 8 mm' expressions). goBILDA: pitch 8 (mm). FRC tube/plate patterns: pitch '0.5 in' or '1 in'.
Lengths (diameter_mm, depth_mm, counterbore/countersink sizes, pitch) are numbers in mm or strings with a unit ('0.201 in', '1/4 in', '12.7 mm'); the feature keeps the unit you give.
Types: plain (diameter_mm), counterbore {'diameter','depth'}, countersink {'diameter','angle_deg'}, tapped {'designation': 'M4x0.7'} (metric) or {'designation': '10-32 UNF', 'thread_type': 'ANSI Unified Screw Threads', 'class': '2B'} (inch), optional 'thread_depth_mm'. Extent: through_all (default) or depth_mm. The placement sketch is fully dimensioned (first hole from the origin, the rest from the first). Direction is found automatically (it tries the other way if the first cuts nothing) unless given."""
    doc = _edit_part(app, part)
    return modeling.add_holes(app, doc, plane, diameter_mm, points_mm, grid, depth_mm, through_all,
                              direction, counterbore, countersink, tapped, flat_bottom, name)


@inventor_tool
def rectangular_pattern(
    app,
    features: list[str],
    x_axis: AxisRef,
    x_count: int,
    x_spacing_mm: float,
    y_axis: Optional[AxisRef] = None,
    y_count: int = 1,
    y_spacing_mm: float = 0.0,
    x_reverse: bool = False,
    y_reverse: bool = False,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Pattern features (by name, see list_features) in one or two directions. Axes: 'X'|'Y'|'Z', a work axis name, or {'edge_near_mm': [x,y,z]}. Spacing is centre to centre."""
    doc = _edit_part(app, part)
    return modeling.rectangular_pattern(app, doc, features, x_axis, x_count, x_spacing_mm, y_axis, y_count,
                                        y_spacing_mm, x_reverse, y_reverse, name)


@inventor_tool
def circular_pattern(
    app,
    features: list[str],
    axis: AxisRef,
    count: int,
    angle_deg: float = 360.0,
    reverse: bool = False,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Pattern features around an axis ('X'|'Y'|'Z', a work axis name, {'edge_near_mm': p} or {'cylinder_near_mm': p}); count copies fitted within angle_deg."""
    doc = _edit_part(app, part)
    return modeling.circular_pattern(app, doc, features, axis, count, angle_deg, reverse, name)


@inventor_tool
def mirror_features(app, features: list[str], plane: PlaneRef, name: Optional[str] = None, part: Optional[str] = None):
    """Mirror features (by name) across 'XY'|'XZ'|'YZ', a work plane, or a planar face {'face_near_mm': p}."""
    doc = _edit_part(app, part)
    return modeling.mirror_features(app, doc, features, plane, name)


@inventor_tool
def fillet_edges(
    app,
    edges_near_mm: list[list[float]],
    radius_mm: float,
    tolerance_mm: float = 2.0,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Fillet specific edges, each picked by an approximate point on it ([x,y,z] part mm; get points from get_selection, find_geometry or the model's dimensions). One fillet feature."""
    doc = _edit_part(app, part)
    return modeling.fillet_edges(app, doc, edges_near_mm, radius_mm, tolerance_mm, name)


@inventor_tool
def chamfer_edges(
    app,
    edges_near_mm: list[list[float]],
    distance_mm: float,
    tolerance_mm: float = 2.0,
    name: Optional[str] = None,
    part: Optional[str] = None,
):
    """Equal-distance chamfer on specific edges, each picked by an approximate point on it ([x,y,z] part mm)."""
    doc = _edit_part(app, part)
    return modeling.chamfer_edges(app, doc, edges_near_mm, distance_mm, tolerance_mm, name)


@inventor_tool
def add_face_constraint(
    app,
    kind: Literal["mate", "flush", "angle", "axis_mate", "insert"],
    occurrence_one: Optional[str] = None,
    near_one_mm: Optional[list[float]] = None,
    occurrence_two: Optional[str] = None,
    near_two_mm: Optional[list[float]] = None,
    offset_mm: float = 0.0,
    angle_deg: float = 0.0,
    opposed: bool = True,
    tolerance_mm: float = 5.0,
    name: Optional[str] = None,
    document: Optional[str] = None,
):
    """Assembly constraint on real geometry: mate/flush/angle between planar faces, axis_mate between cylindrical faces (coaxial), insert between circular edges (coaxial + faces touching; opposed flips one part). Pick each with an occurrence path and an approximate point in assembly mm, or omit occurrences to use the two items selected in Inventor. Occurrence ONE moves. Use list_constraints/edit_constraint to adjust."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    return modeling.add_face_constraint(app, doc, find_occurrence, kind, occurrence_one, near_one_mm,
                                        occurrence_two, near_two_mm, offset_mm, angle_deg, opposed,
                                        tolerance_mm, name)


@inventor_tool(retry=True, read_only=True)
def measure(app, a: dict[str, Any], b: dict[str, Any], document: Optional[str] = None):
    """Minimum distance between two targets (plus the angle when both are planes/lines). Each target is {'point_mm': [x,y,z]}, {'origin': 'XY'|'XZ'|'YZ'|'X'|'Y'|'Z'|'point', 'occurrence'?} or {'near_mm': [x,y,z], 'pick': 'face'|'plane'|'cylinder'|'edge'|'circle', 'occurrence': 'Part:1' (assemblies only), 'tolerance_mm'?}. Coordinates are document mm (assembly mm in an assembly). Changes nothing."""
    doc = find_document(app, document)
    return modeling.measure(app, doc, find_occurrence, a, b)


@inventor_tool(destructive=True)   # overwrite=True replaces files
def export_parts(
    app,
    folder: str,
    format: Literal["step", "stl", "iges", "sat", "dxf_flat"] = "step",
    name_by: Literal["file", "part_number"] = "file",
    overwrite: bool = False,
    include_suppressed: bool = False,
    document: Optional[str] = None,
):
    """Export every distinct part used by an assembly (any depth) into a folder, one file each. dxf_flat writes sheet-metal flat patterns for a laser/router vendor (other parts are skipped; a missing flat pattern is created in memory, not saved). Existing files are skipped unless overwrite=true."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    return modeling.export_parts(app, doc, folder, format, name_by, overwrite, include_suppressed)


@inventor_tool(destructive=True)   # pdf_path is overwritten
def create_drawing(
    app,
    model: Optional[str] = None,
    views: Optional[list[Literal["top", "right", "iso"]]] = None,
    base: Literal["front", "top", "right", "back", "bottom", "left", "iso_top_right", "iso_top_left"] = "front",
    scale: Optional[float] = None,
    style: Literal["hidden_lines", "visible_lines", "shaded"] = "hidden_lines",
    template: Optional[str] = None,
    pdf_path: Optional[str] = None,
):
    """New drawing of a saved part or assembly (model: name/path; default the active document): a base view plus projected views (default top, right, iso), scaled to fit the sheet. Optionally exports a PDF. The drawing stays unsaved; save it with save_document(save_as=...)."""
    model_doc = resolve_document(app, model, (K_PART, K_ASSEMBLY))
    return modeling.create_drawing(app, model_doc, views, base, scale, style, template, pdf_path)


# ---------------------------------------------------------------------------
# escape hatch
# ---------------------------------------------------------------------------
SCRIPTING_ENABLED = env_flag("INVENTOR_MCP_ENABLE_SCRIPTING", False)

if SCRIPTING_ENABLED:

    # Survives between script calls, so a long job can be split across several calls.
    SCRIPT_STATE: dict[str, Any] = {}

    def _jsonable(v: Any) -> Any:
        try:
            json.dumps(v)
            return v
        except (TypeError, ValueError):
            if isinstance(v, dict):
                return {str(k): _jsonable(x) for k, x in v.items()}
            if isinstance(v, (list, tuple, set)):
                return [_jsonable(x) for x in v]
            return str(v)

    # Set when a script raises; the next script must acknowledge it (circuit breaker).
    LAST_SCRIPT_ERROR = adsk_proxy.SCRIPT_BREAKER  # shared with Autodesk's code tools

    @inventor_tool(destructive=True)
    def run_inventor_script(app, code: str, acknowledge_error: bool = False):
        """Run Python against the Inventor COM API for anything the other tools don't cover. Globals: app, doc (active document), items(coll) for 1-based collections, find_document(app, name), find_occurrence(asm_def, 'A:1/B:1'), resolve_document(app, ref), open_for_edit(app, doc), com_type(obj), to_cm/to_mm, math, state (a dict kept between calls). Assign to `result` (JSON-able) to return a value; print() output is returned too. Internal units are cm and radians. Enum gotchas: kPlaneSurface=5890 (5891 is cylinder); Plane.Normal ignores face sense. Draw sketch geometry from plain Point2d coordinates, then Merge endpoints of lines you drew (never Merge into a projected/reference point; build on it instead), then dimension it fully from design-intent references (DimensionConstraints.AddTwoPointDistance / AddDiameter / AddOffset; DimensionOrientationEnum kHorizontalDim=19201, kVerticalDim=19202, kAlignedDim=19203) and check Sketch.ConstraintStatus == 51713 (fully constrained; 51714 = under). Exceptions, left undimensioned: lightening-pocket sketches and data-driven geometry computed here (simulation results, fitted curves, many loft sections); name them after their source. Use scripts for that computation, then build the geometry with create_sketch_3d / loft / sweep where possible. Each script runs in one transaction on the ACTIVE document: if it raises, that document's changes are rolled back, but edits to other documents are not, so activate the document you edit first. After a failed script the next call is refused until you pass acknowledge_error=true; first check state with a read-only script and do not retry the same goal with a riskier API call."""
        if LAST_SCRIPT_ERROR and not acknowledge_error:
            return {
                "ok": False,
                "refused": True,
                "error": "The previous script failed (changes to the active document were rolled back). Re-read the "
                "error, check document state, and tell the user before modifying again. Pass "
                "acknowledge_error=true to run anyway.",
                "previous_error": LAST_SCRIPT_ERROR.get("error", "")[-1500:],
            }
        LAST_SCRIPT_ERROR.clear()
        buf = io.StringIO()
        scope: dict[str, Any] = {
            "app": app,
            "doc": app.ActiveDocument,
            "items": items,
            "find_document": find_document,
            "find_occurrence": find_occurrence,
            "resolve_document": resolve_document,
            "open_for_edit": open_for_edit,
            "com_type": com_type,
            "to_cm": to_cm,
            "to_mm": to_mm,
            "math": math,
            "state": SCRIPT_STATE,
            "result": None,
        }

        # A script-local print: redirect_stdout would swap sys.stdout for the whole
        # process (and the stdio transport) while the script runs on the COM thread.
        def _print(*args, **kwargs):
            if kwargs.get("file") is None:
                kwargs["file"] = buf
            print(*args, **kwargs)

        scope["print"] = _print
        txn = None
        try:
            if app.ActiveDocument is not None:
                txn = app.TransactionManager.StartTransaction(app.ActiveDocument, "MCP script")
        except Exception:  # noqa: BLE001 - scripts still run without undo grouping
            txn = None
        try:
            exec(compile(code, "<inventor_script>", "exec"), scope)
        except BaseException:  # incl. SystemExit from exit(): never leave the transaction open
            err = traceback.format_exc(limit=5)
            rolled_back = False
            if txn is not None:
                try:
                    txn.Abort()
                    rolled_back = True
                except Exception:  # noqa: BLE001
                    pass
            LAST_SCRIPT_ERROR["error"] = err
            return {"ok": False, "stdout": buf.getvalue()[-4000:], "error": err,
                    "rolled_back": rolled_back}
        if txn is not None:
            try:
                txn.End()
            except Exception:  # noqa: BLE001
                pass
        return {"ok": True, "stdout": buf.getvalue()[-4000:], "result": _jsonable(scope.get("result"))}


def main() -> None:
    import argparse
    import sys

    if sys.argv[1:2] and sys.argv[1] in ("install", "uninstall", "status"):
        from .installer import main as installer_main
        raise SystemExit(installer_main(sys.argv[1:]))

    parser = argparse.ArgumentParser(description="Autodesk Inventor MCP server")
    parser.add_argument("--http", action="store_true", help="serve streamable HTTP instead of stdio")
    parser.add_argument("--port", type=int, default=27184)
    args = parser.parse_args()
    if args.http:
        if _SDK2:
            mcp.run(transport="streamable-http", host="127.0.0.1", port=args.port)
        else:
            mcp.settings.host = "127.0.0.1"
            mcp.settings.port = args.port
            mcp.run(transport="streamable-http")
    else:
        mcp.run()


if __name__ == "__main__":
    main()
