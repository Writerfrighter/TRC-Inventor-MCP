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
from typing import Any, Literal, Optional

try:  # MCP Python SDK 2.x
    from mcp.server.mcpserver import Image, MCPServer as _Server
    from mcp.server.mcpserver.exceptions import ToolError

    _SDK2 = True
except ImportError:  # SDK 1.x
    from mcp.server.fastmcp import FastMCP as _Server, Image
    from mcp.server.fastmcp.exceptions import ToolError

    _SDK2 = False

from contextlib import asynccontextmanager, contextmanager

from . import adsk_proxy, joints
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

# PartFeatureOperationEnum
OPERATIONS = {"join": 20481, "cut": 20482, "intersect": 20483, "new_body": 20485}
# PartFeatureExtentDirectionEnum
DIRECTIONS = {"positive": 20993, "negative": 20994, "symmetric": 20995}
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
        yield {}


mcp = _Server(
    "inventor",
    lifespan=_lifespan,
    instructions=(
        "Tools for a live Autodesk Inventor session. Units: mm, degrees, kg. "
        "Start with inventor_status or list_documents. Use capture_view to see the "
        "model after changes. Parameter edits are the safest way to change "
        "geometry; prefer them over rebuilding features. Occurrence names look "
        "like 'Part:1'; use '/' to reach into sub-assemblies. To lighten a flat "
        "plate, call plan_lightening_pockets, show the user the preview, then "
        "apply_lightening_pockets with the plan_id. Every sketch you create or edit must "
        "end fully dimensioned (Sketch.ConstraintStatus == 51713), except lightening-pocket "
        "sketches, which stay undimensioned. Dimension from design intent, not just the "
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


def inventor_tool(fn=None, *, retry: bool = False):
    """Register ``fn(app, **kwargs)`` as an MCP tool that runs on the COM thread.

    retry=True: the tool is read-only or idempotent, so the whole call may be re-run when
    Inventor rejects a call as busy. Leave it False for anything that adds or deletes.
    """
    if fn is None:
        return lambda f: inventor_tool(f, retry=retry)
    sig = inspect.signature(fn)
    params = list(sig.parameters.values())[1:]  # drop `app`

    async def wrapper(**kwargs: Any):
        busy = [(jid, j["tool"]) for jid, j in JOBS.items() if not j["future"].done()]
        if busy and fn.__name__ != "inventor_status":
            jid, tool = busy[0]
            raise ToolError(
                f"Inventor is still busy with job {jid} ({tool}); it may be hung. Call "
                f"job_result('{jid}') or ask the user to check Inventor. No new calls until it finishes."
            )
        fut = asyncio.ensure_future(bridge.call(fn, _retry_whole=retry, **kwargs))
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
    try:
        # plain JSON text results; no output schemas to keep in sync
        mcp.add_tool(wrapper, name=fn.__name__, description=fn.__doc__, structured_output=False)
    except TypeError:  # older 1.x without structured_output
        mcp.add_tool(wrapper, name=fn.__name__, description=fn.__doc__)
    return fn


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


try:
    mcp.add_tool(job_result, name="job_result", description=job_result.__doc__, structured_output=False)
except TypeError:
    mcp.add_tool(job_result, name="job_result", description=job_result.__doc__)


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
    candidates = []
    for doc in items(app.Documents):
        full = (doc.FullFileName or "").lower()
        names = {
            full,
            os.path.basename(full),
            os.path.splitext(os.path.basename(full))[0],
            (doc.DisplayName or "").lower(),
        }
        if key in names:
            return doc
        if ("\\" in key and full.endswith(key)) or ("\\" not in key and key in os.path.basename(full)):
            candidates.append(doc)
    if len(candidates) == 1:
        return candidates[0]
    if candidates:
        raise InventorError(
            f"'{document}' matches several open documents: "
            + ", ".join(d.FullFileName for d in candidates)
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
    parts = [p for p in path.replace("\\", "/").split("/") if p]
    if not parts:
        raise InventorError("Empty occurrence path.")
    collection = asm_def.Occurrences
    occ = None
    for depth, name in enumerate(parts):
        match = None
        for candidate in items(collection):
            if candidate.Name.lower() == name.lower():
                match = candidate
                break
        if match is None:
            available = ", ".join(o.Name for o in items(collection))
            where = "/".join(parts[:depth]) or "the top level"
            raise InventorError(
                f"No occurrence '{name}' under {where}. Available: {available}"
            )
        occ = match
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
@inventor_tool(retry=True)
def inventor_status(app):
    """Check the Inventor connection: version, active document, open document count."""
    active = app.ActiveDocument
    return {
        "connected": True,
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


@inventor_tool(retry=True)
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


@inventor_tool(retry=True)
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


@inventor_tool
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


@inventor_tool(retry=True)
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


@inventor_tool(retry=True)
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
@inventor_tool(retry=True)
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


@inventor_tool(retry=True)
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
@inventor_tool(retry=True)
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


@inventor_tool(retry=True)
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


@inventor_tool(retry=True)
def sketch_and_extrude(
    app,
    shape: Literal["rectangle", "circle"],
    plane: Literal["XY", "XZ", "YZ"] = "XY",
    width: float = 50.0,
    height: float = 50.0,
    diameter: float = 25.0,
    center_x: float = 0.0,
    center_y: float = 0.0,
    distance: float = 10.0,
    through_all: bool = False,
    direction: Literal["positive", "negative", "symmetric"] = "positive",
    operation: Literal["join", "cut", "intersect", "new_body"] = "join",
    name: Optional[str] = None,
    document: Optional[str] = None,
):
    """Sketch a rectangle (width x height) or circle (diameter) centred at (center_x, center_y) on an origin plane and extrude it. All mm. The sketch is fully dimensioned (size, plus position from the part origin, which is what center_x/center_y are measured from); the result reports sketch_status. Re-reference those location dimensions afterwards if something other than the origin drives the position. The first feature in an empty part must use 'join' or 'new_body'."""
    doc = require(find_document(app, document), K_PART)
    cd = doc.ComponentDefinition
    tg = app.TransientGeometry
    txn = app.TransactionManager.StartTransaction(doc, "MCP sketch_and_extrude")
    try:
        out = _sketch_and_extrude_body(
            app, doc, cd, tg, shape, plane, width, height, diameter, center_x, center_y,
            distance, through_all, direction, operation, name,
        )
    except Exception:
        txn.Abort()  # roll back the half-built sketch instead of leaving it in the document
        raise
    txn.End()
    return out


def _sketch_and_extrude_body(app, doc, cd, tg, shape, plane, width, height, diameter, center_x,
                             center_y, distance, through_all, direction, operation, name):
    sketch = cd.Sketches.Add(cd.WorkPlanes.Item(ORIGIN_PLANES[plane]))
    origin = sketch.AddByProjectingEntity(cd.WorkPoints.Item(1))
    cx, cy = to_cm(center_x), to_cm(center_y)
    at_origin = abs(cx) < 1e-7 and abs(cy) < 1e-7
    # Geometry drawn exactly on the projected origin point confuses Inventor (the points
    # overlap, AddCoincident throws and the sketch stays under-constrained). Draw it slightly
    # off and let the coincident constraint pull it onto the origin.
    if at_origin:
        cx, cy = 0.1, 0.1
    centre = tg.CreatePoint2d(cx, cy)
    if shape == "rectangle":
        hw, hh = to_cm(width) / 2, to_cm(height) / 2
        sketch.SketchLines.AddAsTwoPointCenteredRectangle(centre, tg.CreatePoint2d(cx + hw, cy + hh))
    else:
        sketch.SketchCircles.AddByCenterRadius(centre, to_cm(diameter) / 2)
    dim_error = _dimension_simple_sketch(sketch, tg, origin, shape, at_origin)
    profile = sketch.Profiles.AddForSolid()
    extrudes = cd.Features.ExtrudeFeatures
    definition = extrudes.CreateExtrudeDefinition(profile, OPERATIONS[operation])
    if through_all:
        definition.SetThroughAllExtent(DIRECTIONS[direction])
    else:
        definition.SetDistanceExtent(to_cm(distance), DIRECTIONS[direction])
    feature = extrudes.Add(definition)
    if name:
        feature.Name = name
    out = {
        "feature": feature.Name,
        "sketch": sketch.Name,
        "health_status": safe(lambda: feature.HealthStatus),
        "sketch_status": SKETCH_STATUS.get(safe(lambda: sketch.ConstraintStatus), "unknown"),
    }
    if dim_error:
        out["dimension_error"] = dim_error
    return out


SKETCH_STATUS = {51713: "fully_constrained", 51714: "under_constrained", 51715: "over_constrained", 51716: "unknown"}
K_HORIZONTAL_DIM, K_VERTICAL_DIM = 19201, 19202


def _locate_from_origin(sketch: Any, tg: Any, origin: Any, point: Any, label_offset: float,
                        at_origin: bool = False) -> None:
    """Fix a sketch point's position relative to the projected origin point: a horizontal and
    a vertical distance, or an alignment constraint where the distance would be zero."""
    gc, dc = sketch.GeometricConstraints, sketch.DimensionConstraints
    x, y = point.Geometry.X, point.Geometry.Y
    if at_origin or (abs(x) < 1e-7 and abs(y) < 1e-7):
        gc.AddCoincident(point, origin)
        return
    if abs(x) < 1e-7:
        gc.AddVerticalAlign(origin, point)
    else:
        dc.AddTwoPointDistance(origin, point, K_HORIZONTAL_DIM, tg.CreatePoint2d(x / 2, y + label_offset))
    if abs(y) < 1e-7:
        gc.AddHorizontalAlign(origin, point)
    else:
        dc.AddTwoPointDistance(origin, point, K_VERTICAL_DIM, tg.CreatePoint2d(x + label_offset, y / 2))


def _dimension_simple_sketch(sketch: Any, tg: Any, origin: Any, shape: str,
                             at_origin: bool = False) -> Optional[str]:
    """Dimension the single rectangle or circle sketch_and_extrude just drew. Never fails the
    tool: on an API error it returns the message and the sketch is left as drawn."""
    try:
        dc = sketch.DimensionConstraints
        if shape == "circle":
            circle = next(e for e in items(sketch.SketchCircles))
            c, r = circle.CenterSketchPoint, circle.Radius
            dc.AddDiameter(circle, tg.CreatePoint2d(c.Geometry.X + r * 1.5, c.Geometry.Y + r * 1.5))
            _locate_from_origin(sketch, tg, origin, c, r + 1.0, at_origin)
            return None
        lines = [ln for ln in items(sketch.SketchLines) if not ln.Construction]
        horiz = next(ln for ln in lines if abs(ln.Geometry.Direction.Y) < 1e-9)
        vert = next(ln for ln in lines if abs(ln.Geometry.Direction.X) < 1e-9)
        for ln, orient in ((horiz, K_HORIZONTAL_DIM), (vert, K_VERTICAL_DIM)):
            a, b = ln.StartSketchPoint, ln.EndSketchPoint
            mx, my = (a.Geometry.X + b.Geometry.X) / 2, (a.Geometry.Y + b.Geometry.Y) / 2
            text = tg.CreatePoint2d(mx, my + 1.0) if orient == K_HORIZONTAL_DIM else tg.CreatePoint2d(mx + 1.0, my)
            dc.AddTwoPointDistance(a, b, orient, text)
        # Locate the rectangle by its centre point if the centred-rectangle call made one
        # (it is constrained to the diagonals); otherwise by a corner.
        cx = sum(p.Geometry.X for ln in lines for p in (ln.StartSketchPoint,)) / len(lines)
        cy = sum(p.Geometry.Y for ln in lines for p in (ln.StartSketchPoint,)) / len(lines)
        centre = None
        for p in items(sketch.SketchPoints):
            if abs(p.Geometry.X - cx) < 1e-6 and abs(p.Geometry.Y - cy) < 1e-6:
                centre = p
                break
        if at_origin and centre is None:
            raise RuntimeError("no centre point found to place on the origin")
        _locate_from_origin(sketch, tg, origin, centre or horiz.StartSketchPoint, 1.0, at_origin)
        return None
    except Exception as exc:  # noqa: BLE001 - report, don't break the extrude
        return f"could not fully dimension sketch: {exc}"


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
@inventor_tool(retry=True)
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


@inventor_tool(retry=True)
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


@inventor_tool
def delete_component(app, occurrence: str, document: Optional[str] = None):
    """Remove an occurrence (and its constraints) from the assembly. The part file on disk is not deleted."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    occ = find_occurrence(doc.ComponentDefinition, occurrence)
    name = occ.Name
    occ.Delete()
    return {"deleted": name}


@inventor_tool
def replace_component(app, occurrence: str, new_path: str, replace_all: bool = False, document: Optional[str] = None):
    """Swap an occurrence for a different file, keeping placement. replace_all swaps every instance of the same file."""
    doc = require(find_document(app, document), K_ASSEMBLY)
    occ = find_occurrence(doc.ComponentDefinition, occurrence)
    occ.Replace(new_path, replace_all)
    return {"replaced": occurrence, "with": new_path, "all_instances": replace_all}


@inventor_tool(retry=True)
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


@inventor_tool(retry=True)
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


@inventor_tool(retry=True)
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
@inventor_tool(retry=True)
def plan_lightening_pockets(
    app,
    part: str,
    web_mm: float = 6.0,
    edge_margin_mm: float = 6.0,
    hole_margin_mm: float = 8.0,
    large_opening_margin_mm: float = 15.0,
    corner_radius_mm: float = 3.2,
    min_pocket_width_mm: float = 12.0,
    min_pocket_area_mm2: float = 200.0,
    style: Literal["uniform", "spokes"] = "uniform",
    cell_sizes_mm: Optional[list[float]] = None,
    truss_angle_deg: Optional[float] = None,
):
    """Plan triangular-truss lightening pockets for a flat plate and return a preview image plus stats (mass saved, pocket count). Changes nothing. part: part name/path, or occurrence in the active assembly ('Turret_Plate:1'). style 'uniform' (default, cleanest look): constant-width webs, and pockets that hit a hole's keep-out are trimmed with a straight edge along a truss direction, so every hole sits in a solid pad. style 'spokes': pockets wrap around holes and holes are tied in with extra spokes. Large openings (e.g. bearing tracks) get a wider margin and pockets follow their curve. Corners become real Inventor fillets of corner_radius_mm (3.2 mm suits a 1/4" bit). truss_angle_deg pins the truss rotation (0 = triangles with a horizontal edge, 30 = pointing sideways); by default both are tried. Apply with apply_lightening_pockets(plan_id)."""
    from . import pocketing

    pocketing.require_shapely()
    doc = resolve_document(app, part, (K_PART,))
    settings = pocketing.PocketSettings(
        web=web_mm, edge_margin=edge_margin_mm, hole_margin=hole_margin_mm,
        opening_margin=large_opening_margin_mm, corner_radius=corner_radius_mm,
        min_width=min_pocket_width_mm, min_area=min_pocket_area_mm2, style=style, support_holes=(style == "spokes"),
        cell_sizes=list(cell_sizes_mm) if cell_sizes_mm else None,
        angles=[truss_angle_deg] if truss_angle_deg is not None else None,
    )
    if corner_radius_mm * 2 > min_pocket_width_mm:
        raise InventorError("min_pocket_width_mm must be at least twice corner_radius_mm.")
    r = pocketing.plan(app, doc, settings)
    return [json.dumps(r["stats"], indent=1), Image(data=r["png"], format="png")]


@inventor_tool
def apply_lightening_pockets(app, plan_id: str, replace_existing: bool = True):
    """Cut a planned set of lightening pockets (from plan_lightening_pockets) into the part: one through-cut feature 'Lightening Pockets' plus fillet feature(s) 'Pocket Fillets'. Existing pockets from an earlier run are replaced only after the new ones succeed; on any failure the part is left as it was. Reports mass before/after against the plan. The pocket sketch is intentionally left undimensioned (team rule: pockets are regenerated, not hand-edited). Does not save."""
    from . import pocketing

    plan = pocketing.PLANS.get(plan_id)
    if plan is None:
        raise InventorError(f"No plan '{plan_id}' (plans are lost when the server restarts). Plan again.")
    previous = app.ActiveDocument
    doc = open_for_edit(app, resolve_document(app, plan["path"], (K_PART,)))
    try:
        return pocketing.apply(app, doc, plan_id, replace_existing=replace_existing)
    finally:
        if previous is not None:
            safe(lambda: previous.Activate())


@inventor_tool
def remove_lightening_pockets(app, part: str):
    """Delete lightening pockets made by apply_lightening_pockets (pocket cut, its fillets and sketch) from a part. Does not save."""
    from . import pocketing

    previous = app.ActiveDocument
    doc = open_for_edit(app, resolve_document(app, part, (K_PART,)))
    try:
        removed = pocketing.remove_pockets(doc)
        cd = doc.ComponentDefinition
        return {"part": doc.DisplayName, "removed": removed, "mass_g": round(cd.MassProperties.Mass * 1000, 1)}
    finally:
        if previous is not None:
            safe(lambda: previous.Activate())


# ---------------------------------------------------------------------------
# export
# ---------------------------------------------------------------------------
@inventor_tool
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

    @inventor_tool
    def run_inventor_script(app, code: str, acknowledge_error: bool = False):
        """Run Python against the Inventor COM API for anything the other tools don't cover. Globals: app, doc (active document), items(coll) for 1-based collections, find_document(app, name), find_occurrence(asm_def, 'A:1/B:1'), resolve_document(app, ref), open_for_edit(app, doc), com_type(obj), to_cm/to_mm, math, state (a dict kept between calls). Assign to `result` (JSON-able) to return a value; print() output is returned too. Internal units are cm and radians. Enum gotchas: kPlaneSurface=5890 (5891 is cylinder); Plane.Normal ignores face sense. Draw sketch geometry from plain Point2d coordinates, then Merge endpoints of lines you drew (never Merge into a projected/reference point; build on it instead), then dimension it fully from design-intent references (DimensionConstraints.AddTwoPointDistance / AddDiameter / AddOffset; DimensionOrientationEnum kHorizontalDim=19201, kVerticalDim=19202, kAlignedDim=19203) and check Sketch.ConstraintStatus == 51713 (fully constrained; 51714 = under). Lightening-pocket sketches are the exception: leave them undimensioned. Each script runs in one transaction on the ACTIVE document: if it raises, that document's changes are rolled back, but edits to other documents are not, so activate the document you edit first. After a failed script the next call is refused until you pass acknowledge_error=true; first check state with a read-only script and do not retry the same goal with a riskier API call."""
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
