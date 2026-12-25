# Changelog

## Unreleased

- Ask for your robot in Blender or AdvantageScope: `export_robot`. Arms, slides and wheels come out rigged. Blender gets a `.blend` with one bone per mechanism that only turns or slides the way the real one does; AdvantageScope gets a robot in its assets folder with one component per mechanism. Mechanisms can be subassemblies or parts inside them. Parts nobody can see from outside are left out, which AdvantageScope needs because it draws every copy in full. Materials keep their Inventor names, with a matching finish in Blender.
- Inventor's own shortcuts work while a Shaper card is open. Clicking a hole opens the card, and until you closed it Inventor ignored `S` (New Sketch), `P`, `M` and the rest. Pressing a letter now closes the card and runs Inventor's shortcut.
- Shaper no longer takes `A` (Center Point Arc) and `Shift+A`. Part Search is `Ctrl+Shift+G` and auto-assemble is `Ctrl+Shift+A`; Bolt is still `Ctrl+Shift+B`. Change them in Inventor's Customize dialog.
- Enter, Esc and the arrow keys work in Shaper's Part Search box. Only the mouse did before.

## 0.8.0 (2026-12-23)

- Lightening pockets: the **Spokes** style is new. Ribs run from hole to hole and meet in pairs at the plate's edge, like the team's hand-pocketed 2026 shooter sideplates. It offers up to 4 looks, can give two paired plates the same ribs (`match_part`, or select both), and its taste can be edited in `ribs.json`. It needs the Shaper add-in; the server's own planner now only does the uniform style.
- Lightening pockets: plates are read 2 to 3 times faster, and slivers on curved edges no longer count as holes (they left solid spots in the pattern).
- Tapped connections. Two plates with a gap can be joined with a standoff tapped at both ends and a screw from each side, instead of a bolt, nut and spacer: set **Nut** to **Tapped standoff** on the bolt card or on auto-assembly's Bolts row, or ask in chat (`tapped_standoffs`).
- Screws go into tapped holes from the clearance side whichever hole you click first, stop short of a blind hole's bottom, and the card says how much thread they get. A plain hole at the tap drill size of the screw through the other plate counts as tapped.
- Spacers are bored for the larger of the two holes they sit between.
- **Add CAM**, on Shaper's tab in a part, adds the team's Omio router program to a flat plate. It picks the aluminum or polycarbonate program from the part's material: drill, holes and outline with one 1/8" bit. Shaper checks the finished toolpaths against the plate, and puts the part's file back as it was if they'd cut into it or Inventor CAM can't make one. Needs Inventor CAM.
- Four Shaper tools in chat: `search_parts` finds vendor parts in the CAD library, `insert_part` puts a bolt, bearing, shaft or belt in the holes you name or select (one undo step), `size_drive` sizes belts, chains and gears, and `check_hardware` lists broken constraints and loose fasteners.
- Parts with a `/` in their name, such as Shaper's `1/2` in bolts, can be used in other tools. They used to be "not found".
- Shaper's assembly check also reports broken joints, and no longer calls a fastener held by a joint loose.
- Closing Inventor's window is noticed even if Inventor was busy when the server connected. Before, that Inventor could keep running with no window.
- `inventor_status` stops warning about unsaved documents in a closed Inventor once that Inventor has ended.
- `inventor_status` says which copy of the server is running: its version and folder.

## 0.7.1 (2026-12-23)

- `inventor-mcp install` and `status` no longer list the launcher `uv` made for this copy as an old install to remove.
- Install or update with one line, `irm https://raw.githubusercontent.com/Writerfrighter/TRC-Inventor-MCP/main/install.ps1 | iex`. It gets `uv` if needed and works with Smart App Control on, which blocks the `inventor-mcp` command.

## 0.7.0 (2026-12-23)

- Ask for Shaper's auto-assembler in chat: `plan_auto_assembly` lists the bearings, shafts, bolts, belts, gears and motors it would insert and what doesn't fit, and `apply_auto_assembly` inserts all or some of them after you agree, as one undo step. It refuses if the assembly changed in between. Needs the updated Shaper add-in.
- Shaper's part search understands sizes however they're typed (`1/2" hex`, `0.5 hex`, `4 inch`, `36 tooth`, `m4x10`), part numbers without dashes, other names (`bolt`, `locknut`, `pdh`), goBILDA motor speeds (`312 rpm`) and typos. When nothing matches it shows the closest parts and says so. Copies of one product show once, and the search popup opens on your recent parts.
- REV's Control, Driver and Pneumatic Hubs are no longer named "Repair Service" in Shaper.
- Applying pockets checks every hole and edge of the plate first, and asks for a new plan if any moved. Before, a hole moved after planning could end up under a pocket. The Shaper add-in has the same fix.
- When the Python planner refuses an outdated plan, the existing pockets are put back; they used to stay suppressed and renamed.
- Closing Inventor's window now really closes it. The server's connection kept it running with no window, and later calls went to that hidden copy instead of the Inventor you opened next.
- `inventor_status` no longer starts Inventor.
- An icon, for the Claude Desktop extension, the ChatGPT / Codex plugin and clients that show MCP server icons.
- Autodesk's tools (iLogic, Model States, ...) appear once Inventor is running, even if the server started first. They used to stay missing until you reconnected.
- `inventor-mcp install` offers to let Claude Code run the read-only tools without asking each time. Tools that change anything still ask.
- `install` leaves another program's MCP server named `inventor` alone, and keeps an old registration when you answer no.
- Config backups keep the file as it was before the run, one per run, instead of a half-edited copy.
- `install` moves a skill folder that differs from ours to `~/.claude/skills-replaced` instead of deleting it, and `uninstall` removes the skills it installed.
- `apply_lightening_pockets(replace_existing=False)` is honoured with Shaper loaded; it used to replace the pockets anyway.
- The Claude Desktop extension no longer includes the add-in's source, and releases have one `.mcpb` file instead of two.
- CI runs Shaper's name, search, fastener, calculator and pocket planner checks on every pull request. The rest of the add-in needs Inventor and is still tested by hand.

## 0.6.0 (2026-12-22)

- One package with the Shaper add-in inside, installed in two commands: `uv tool install <wheel>` then `inventor-mcp install`. It copies the signed add-in into Inventor's ApplicationPlugins and registers the server with Claude Desktop (including the store app's `Claude-Data` config folder) and Claude Code by absolute path, so nothing depends on `uv` being on Claude's `PATH`. It finds old installs (dev checkouts, the Desktop extension, the Claude Code plugin, stale Shaper copies and `.addin` files), removes what it safely can and keeps their settings. `inventor-mcp status` and `inventor-mcp uninstall` too. The skills are copied into Claude Code.
- With Shaper loaded, `plan_lightening_pockets`, `apply_lightening_pockets` and `remove_lightening_pockets` run inside Inventor. Same pockets; on a 52-hole plate planning went from 25 s to 6 s and applying from 33 s to 21 s. Planning runs on a worker thread, so Inventor stays responsive.

- Build docs: `render_part_thumbnails`, `find_subassemblies`, `render_parts_panel`, `render_exploded_view` and `render_group_explode` make the pictures for an illustrated BOM and a step-by-step assembly guide. They draw in a hidden scratch assembly that's closed unsaved.
- An `inventor-build-docs` skill ships in the Claude and ChatGPT plugins and covers the whole workflow.

## 0.5.0 (2026-12-01)

- `inventor_status` answers straight away while an earlier call is still running, instead of queueing behind it and timing out. It lists the running jobs and how long they've run, and says how to recover: close the dialog Inventor is waiting on, or end a frozen Inventor in Task Manager, after which the next call reconnects without restarting the server.
- Tools carry MCP annotations (read-only, destructive, idempotent), so clients can let inspection tools run without asking and keep approval prompts for the ones that delete, overwrite or discard (`delete_component`, `replace_component`, `close_document`, `save_document`, pocket apply/remove, `run_inventor_script`).
- Removed `sketch_and_extrude`. Use `create_sketch`, `constrain_sketch` and `extrude`, which cover the same shapes with design-intent dimensions.
- Autodesk's `edit_parameter` and `update_document` are hidden like the other duplicates; `set_parameters` and `rebuild_document` do the same in mm.
- Unit tests for the lightening-pocket planner (edge and hole margins, web width, minimum size, symmetry), run in CI along with a check that every manifest carries the same version.

## 0.4.1 (2026-11-30)

- Feature tools no longer leave sketches shared. Inventor marks some sketches shared when a feature consumes them (loft sections especially), which made them show in every feature using them; `extrude`, `revolve`, `loft` and `sweep` now restore each sketch's previous shared state. Sketches you shared yourself stay shared.

## 0.4.0 (2026-11-30)

- `loft` (two or more section sketches), `sweep` (profile along a 2D or 3D path, optional guide rail or taper) and `create_sketch_3d` (spline or polyline through model points, for computed paths). Loft rails and centerlines aren't offered: Inventor's API rejects them from this server.
- `create_sketch` takes three-point arcs (unambiguous on mirrored sketch axes) and splines, and `data_driven: true` for geometry computed from data, which is exempt from the fully-dimensioned rule.
- The server instructions and the `inventor-modeling` skill now cover the exemption and a simulate-then-build workflow: compute paths and sections with a script (when code execution is on), then build them with the structured tools.

## 0.3.0 (2026-11-30)

First public release.

### Install options
- Claude Desktop extension (`.mcpb`) with a settings page: **Allow code execution** (off by default) and **Start Inventor if it isn't running**.
- Claude Code plugin with the same two options.
- ChatGPT desktop app / Codex plugin (local MCP server).
- An `inventor-modeling` skill ships in the Claude and ChatGPT plugins: when to use which tool, design-intent dimensioning, goBILDA and FRC hole patterns, and checking each step.
- `scripts/package.py` builds the `.plugin`, ChatGPT zip and `.mcpb`; the release workflow attaches all three.
- Settings can also be set in `%LOCALAPPDATA%\inventor-mcp\settings.json`; `inventor_status` reports `scripting_enabled`.

### Modeling tools (work with code execution off)
- Sketches from geometry data: `create_sketch`, `constrain_sketch`, `describe_sketch`. Planes can be origin/work/offset planes or a face picked by a point; dimensions accept numbers or expressions; redundant dimensions become driven.
- Features: `extrude`, `revolve`, `add_holes` (plain, counterbore, countersink, tapped metric or inch; hole grids at any pitch, e.g. goBILDA 8 mm or FRC 0.5/1 in; sizes with units; automatic drill direction), `rectangular_pattern`, `circular_pattern`, `mirror_features`, `fillet_edges`, `chamfer_edges`.
- Assemblies: `add_face_constraint` (mate, flush, angle, axis mate, insert on real geometry) and `measure`.
- Output: `export_parts` (every part to STEP/STL/IGES/SAT, or sheet-metal flat patterns to DXF) and `create_drawing` (base + projected views, optional PDF).
- Feature and constraint health is reported in words (`ok`, `driver lost`, ...).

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
- Document names resolve most-specific first (full path, then the document's own name, then file name), preferring open windows over parts loaded behind an assembly or drawing; partial names only match file names; old plans and jobs are cleaned up; cancelled calls stay tracked; a launch that never becomes ready reports an error.
