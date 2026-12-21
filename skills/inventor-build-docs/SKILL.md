---
name: "inventor-build-docs"
description: "Make an illustrated BOM and a LEGO-style assembly guide (parts panels, exploded views with guide lines, short steps) for an Autodesk Inventor assembly via the Inventor MCP."
---

# Inventor build docs

Turns an Inventor assembly into two shareable docs for the build team:

1. **BOM**: every part with a picture, quantity, part number, description and material, grouped as custom / vendor / fasteners.
2. **Assembly guide**: the assembly split into bench-buildable subassemblies, each as a LEGO-style step, then a final-assembly step.

Use it when someone asks for a BOM with pictures, an assembly guide, build instructions, exploded views, or "which parts do I need" for an Inventor assembly.

## Tools (Inventor MCP)

| Tool | Use |
|---|---|
| `inventor_status`, `list_documents` | Find the assembly. Address it by file name with `document=`; do not switch the user's active window. |
| `render_part_thumbnails` | One clean image per parts-only BOM row, plus the BOM data. |
| `find_subassemblies` | Suggested groups, final-assembly parts, existing subassemblies, unresolved references. |
| `render_parts_panel` | The "You need" panel for a group (`labels` for friendly names). |
| `render_exploded_view` | Exploded view with orange guide lines + an assembled view, for a group. |
| `render_group_explode` | Whole assembly with each group pulled out as a block, for the final step. |

All five render in a hidden scratch assembly and never touch the user's files. If a call answers `still_running`, use `job_result`; never re-run it. Images land in `Documents\InventorMCP\<assembly>\`. To put them in a doc, stage them from that folder (request access once) and upload them to the doc. If there's no document tool in this app (e.g. ChatGPT or Codex), write each doc as a Markdown file in that same folder, with the images linked by relative path, and use `- [ ]` checklists the same way.

## Hard rules

- **Never save.** No `save_document`. Never change visibility, appearance, sketches or positions in the user's documents; that's what the scratch-assembly tools are for. If a raw `run_inventor_script` is unavoidable, read only.
- Before and after, check whether documents are dirty. If anything you did marked files as modified, tell the user plainly to close without saving.
- Report unresolved references (missing files) from `find_subassemblies`; leave them out of everything.

## Workflow

### 1. BOM doc

1. `render_part_thumbnails(document=...)`.
2. Sort rows into **custom** (files in the season repo, not CADLibrary), **vendor** (CADLibrary: goBILDA, Axon, WCP, ...) and **fasteners** (Content Center).
3. Build a doc: overview line with unique-part and piece counts, an assembled image, then one table per category: Image | Part | Qty | What it is | Material (custom) or Image | Part number | Qty | Description (vendor) or Image | Size | Type | Qty | Standard (fasteners).
4. Where Inventor has no description, write a short plain one from the image, and say in your reply that those labels were yours.
5. Flag part numbers that don't match their file names, and group vendor subassembly internals (a servo modeled as 12 parts = buy 1 servo).

### 2. Find and check the groups

1. `find_subassemblies(document=...)`.
2. Render each suggested group with `render_exploded_view(also_assembled=True)` and look at it. Merge or split by judgment until each group is something one person builds on the bench, e.g. flywheel stack, motor module, hood, servo module, base + turret ring, side frame. Common fixes: the clustering can split a hood or frame into left/right halves or peel off its belt drive; merge those. Keep shafts, belts and anything joining two groups in final assembly.
3. Work out how power flows (which shaft drives what, gear and belt ratios) from part positions and constraints; this decides final-assembly order (e.g. a hood that pivots on the flywheel shaft must go in before that shaft).

### 3. Per-group pictures

For each group:
- `render_parts_panel(occurrences=..., name=..., labels=...)`. Always pass labels for non-fasteners: short, plain, 2 lines max, e.g. `Standoff\n30mm`, `Flanged bearing\n8mm REX`, `GT2 pulley\n40T (printed)`, `Hood_Plate`. Sizes from goBILDA part numbers (1501-0006-0300 = 30 mm, 2106-4008-1200 = 120 mm shaft); mark printed parts. Screws are labelled automatically.
- `render_exploded_view(occurrences=..., name=...)`. Look at the image. Check screws sit on their head side and in open space, not inside another part. If the axis looks wrong, retry with `axis='x'|'y'|'z'`; if crowded, raise `gap_mm`.

Then `render_group_explode(groups=[...])` for the final step (leave final-assembly parts out of groups so they stay in place; set `offset_mm` per group if the auto spread overlaps).

Combine each exploded image with its assembled image into ONE picture before uploading (Pillow in the workspace): crop the white border off both, exploded on the left (about 70% of the width) with an orange "Exploded" label, a thin grey divider, then the assembled view in its own right-hand column labelled "Done". Never inset "Done" over the explode; it covers parts. One combined picture per step cuts about a third of the scrolling.

Work out the hex key for each step from the screws in it (standard metric socket screws): M3 button head = 2 mm, M4 button head = 2.5 mm, M4 countersunk = 2.5 mm, M4 socket head = 3 mm, M4 nut = 7 mm wrench. For screws you can't size with confidence (vendor hub screws, set screws), write "the key for the ... screws" rather than guessing.

### 4. Assembly guide doc

Structure (keep it this simple; the user asked for LEGO-style):

1. **Before you start** (right under the byline): a "Jump to:" line linking every step heading by its block id (`[3. Hood](#<heading id>)`, separated by " · "), then bullets: every tool needed across all steps, thread-lock (medium-strength blue into metal standoffs, shafts and tapped holes), a link to the BOM doc for part numbers, and "tick the boxes as you go, so the next person knows where you stopped." Add this section after the steps exist, since the links need their heading ids.
2. **Overview**: one sentence on how it's split, the assembled image, a table (#, subassembly, pieces, what it does), a build-order diagram (groups -> final), and a bold "How it's driven:" paragraph of 2-3 sentences.
3. **How to read each step**: one short paragraph: You need = what to pull from the bin (orange number = how many); Exploded with Done beside it = follow each orange line from a part or screw to where it goes; a checklist to tick off.
4. **One section per group**, always in this order: `## N. Name` -> `**Tools:**` line (hex sizes for that step) -> You-need panel -> combined Exploded/Done picture -> 3-7 one-line steps as a checklist (`- [ ]`, never a numbered list). Steps name parts the way the panel does and give counts ("4 × M4 × 8 countersunk"). Put build-order gotchas in the steps (e.g. countersunk screws hidden under the motor go in before the motor).
5. **Final assembly** numbered as the last step (`## 7. Final assembly`), same shape: Tools, panel of the final parts, combined group-explode/finished picture, checklist ending with a functional check (spin by hand, sweep the servo end to end).
6. **Notes** at the end, not the top: steps come from CAD constraints and joints, not a bench build (fix the doc if an order doesn't work); whether the groups exist as Inventor subassemblies yet; unresolved references left out.

No text parts tables in the guide; the panels replace them. Text tables belong in the BOM doc. Keep CAD internals (how the model is structured, missing files) out of the overview; builders read the top, CAD people read the Notes.

### 5. Hand-off

Short: what's in each doc, what you inferred and they should check on the bench, unresolved references, and the never-saved / close-without-saving note if anything is dirty.