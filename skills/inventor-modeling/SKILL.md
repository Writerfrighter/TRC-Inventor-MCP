---
name: inventor-modeling
description: How to model, constrain and export in a live Autodesk Inventor session through the inventor MCP tools. Use when the user asks to sketch, extrude, add holes (goBILDA 8 mm grid, FRC 0.5 in / 1 in patterns, tapped holes), fillet, pattern, constrain parts in an assembly, measure, export STEP/DXF, or make a drawing in Inventor.
---

# Modeling in Inventor with the inventor tools

The inventor MCP server drives the user's running Inventor. Work in small, checked steps: every change lands in their real model.

## Start

1. Call `inventor_status`, then `list_documents`. Note any document with unsaved changes (`dirty`) and leave it alone unless the user asked to edit it.
2. Before editing a part inside an assembly, read the assembly with `get_assembly_tree` and work on the part by occurrence path (`Turret:1/Plate:1`) or file name.
3. Units are mm, degrees and kg unless a length string carries its own unit (`"0.5 in"`). Match the user's units: FRC parts are usually inch, goBILDA/FTC parts metric.

## Build with the structured tools, not scripts

Use these first; reach for `run_inventor_script` only when nothing here fits, and only if code execution is turned on.

| Job | Tool |
|---|---|
| Sketch geometry | `create_sketch`, then `constrain_sketch` until `fully_constrained`; `describe_sketch` to see refs |
| Solid features | `extrude`, `revolve`, `loft` (2+ section sketches), `sweep` (profile along a path, optional guide rail) |
| Computed paths | `create_sketch_3d` (spline or polyline through model points, e.g. a simulated ball path) |
| Holes | `add_holes` (plain, counterbore, countersink, tapped; points or a grid) |
| Repeat / mirror | `rectangular_pattern`, `circular_pattern`, `mirror_features` |
| Edges | `fillet_edges`, `chamfer_edges` (edges picked by a point on them) |
| Assembly | `add_face_constraint` (mate, flush, angle, axis_mate, insert), `add_joint`, `add_origin_constraint` |
| Hardware for lined-up holes | `plan_auto_assembly`, show the user the plan, then `apply_auto_assembly` once they agree (needs Shaper); `tapped_standoffs=True` for tapped standoffs instead of nuts and spacers |
| Vendor parts, one bolt / bearing / shaft / belt | `search_parts`, `insert_part`, `size_drive`; `check_hardware` afterwards (needs Shaper) |
| Check | `measure`, `get_physical_properties`, `check_interference`, `capture_view` |
| Output | `export_parts` (STEP/STL, sheet-metal DXF), `export_document`, `create_drawing` |
| Rigged for Blender or AdvantageScope | `export_robot`: call it without `mechanisms` for suggestions, ask the user which to rig, then export |

## Sketch rules

- Draw at the real coordinates. Give points as `[x, y, z]` model mm on faces (`{"face_near_mm": [x, y, z]}`), since face sketch axes are rarely obvious; the result reports the sketch axes.
- Prefer three-point arcs (`start`, `through`, `end`); a centre arc's `ccw` follows the sketch axes, which can be mirrored relative to the model (the XZ plane's x points along -X).
- Every sketch must end `fully_constrained`, with two exceptions that stay undimensioned:
  - Lightening-pocket sketches (regenerate with `plan_lightening_pockets` / `apply_lightening_pockets`).
  - Data-driven geometry: anything computed by a simulation or fitted to data, such as a simulated ball path or dozens of loft sections. Pass `data_driven: true`, name the sketch after its source (`Sim Ball Path v3`), and tell the user it's data-driven. Dimensioning it would only freeze numbers nobody chose.
- Dimension from design intent, not from the origin by habit:
  - Mating holes: the spacing between them plus one location from the feature they line up with.
  - goBILDA grid holes: from one anchor hole in multiples of the 8 mm pitch (24 mm between pattern centres).
  - FRC tube and plate holes: 0.5 in or 1 in pitch from an anchor hole or the tube end.
  - Motion-driven geometry: from axle or wheel centres, or from parameters.
  - Use the origin only where the part is modelled around it.
- If a constraint is refused as redundant, don't force it; read `constraint_errors` / `constraint_notes` and move on.

## Simulate, then build

When geometry is better found by simulation than by hand (a ball trajectory through a transfer, clearance along a path, a funnel wall that has to follow the ball), and code execution is on:

1. Compute it with `run_inventor_script` (or plain Python in a script) and keep the numbers: points along the path, section sizes.
2. Build from the results with the structured tools: `create_sketch_3d` for the path, `create_sketch` with `data_driven: true` for sections, then `sweep` or `loft`.
3. Keep the hand-designed parts dimensioned from intent (mounting tabs, holes, plate outlines). Only the computed geometry is exempt.
4. Prefer a sweep of one section along the computed path, or a loft through a few sections, over many sections where the shape allows it.

Lofts here take sections only (no rails or centerline; Inventor's API refuses them from this server). For a section that changes size along a curve, use `sweep` with a `guide_rail`.

## Hole patterns

- goBILDA: `grid: {"anchor_mm": p, "pitch": 8, "cells": [[0,0],[3,0]]}`, typically 4 mm clearance holes.
- FRC: `grid: {"anchor_mm": p, "pitch": "0.5 in", ...}`; `#10` clearance is `"0.201 in"`, `1/4"` clearance `"0.257 in"`.
- Tapped: `{"designation": "M4x0.7"}` or `{"designation": "10-32 UNF", "thread_type": "ANSI Unified Screw Threads", "class": "2B"}`.
- The drill direction is found automatically; check the reported `health` is `ok` and that mass went down.

## Verify every step

After each modifying call: check `health` (`ok`), then confirm with `get_physical_properties` (mass/volume changed as expected) or `capture_view`. If a feature reports a problem, stop and look before adding more on top.

## Safety

- After any COM exception, stop. Inspect with a read-only call and tell the user before retrying; never retry the same goal with a riskier call.
- If a tool answers `still_running`, call `job_result` with the job id; never re-run the tool.
- Nothing is saved unless `save_document` is called. Don't save or close the user's documents without asking; `close_document` refuses to drop unsaved changes unless told to.
- Exports write files; use the folder the user names and don't overwrite unless they agree.
