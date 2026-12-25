# CLAUDE.md

Python MCP server (`src/inventor_mcp`) that drives a live Autodesk Inventor over COM, plus the C# Shaper add-in (`addin/`) that runs inside Inventor. Windows only. Units are mm, degrees and kg at every tool boundary; Inventor's API is cm and radians, and the server converts.

## Hard rules

- Use your own shell for git, dotnet, builds and tests. Never use the Inventor MCP's `run_inventor_script` or `execute_python_script` (or any iLogic tool) as a general shell. They run code inside the server or Inventor with the user's permissions.
- Never run `uv sync`, `git pull` or anything else that rewrites `.venv` or the source while Claude Desktop or the MCP server is running from this folder. Ask the user to quit Claude Desktop first.
- To start Inventor, go through `explorer.exe <Inventor.exe>` (see `com_bridge._start`). Started through COM it never exits when its window closes; started as a child process it dies with its parent.
- Don't overwrite a loaded add-in DLL. A running Inventor locks it; `install_addin.py` renames the old files to `*.old<stamp>` and copies the new ones in.
- Sign before anything copies a build (`build(signed=True)`), so there is never a half-signed install. Smart App Control blocks unsigned DLLs and test programs it hasn't seen.
- Keep the C# pocket planner (`addin/Pockets.cs`) and the Python one (`src/inventor_mcp/pocketing.py`) giving the same layouts. Check with `scripts/pocket_check.py` (below).

## Dev setup

- Dev PCs run the server from this repo's `.venv` (`.venv\Scripts\python.exe -m inventor_mcp`). That is why the `uv sync` / `git pull` rule above matters.
- Some PCs (e.g. Noah's laptop) run the installed release instead (`uv tool install` + `inventor-mcp install`), not this checkout. Before testing a change live, check which one the client runs: `inventor_status` reports the server's `version` and `folder`, and `inventor-mcp status` shows what's installed.

## Tests, exactly as CI runs them (`.github/workflows/ci.yml`, windows-latest)

```
uv lock --check
uv run python -c "import inventor_mcp.server; print('import ok')"
uv run --with pytest pytest -q tests
npx -y @anthropic-ai/mcpb validate manifest.json
dotnet run --project addin-test/NamesTest.csproj -c Release
dotnet run --project addin-test/pockets -c Release -- tests/pocket_baseline.json
dotnet run --project addin-test/cam -c Release
```

CI also checks that every manifest is valid JSON and that the version is the same in `pyproject.toml`, `manifest.json`, `plugin.json`, `.claude-plugin/plugin.json`, `src/inventor_mcp/__init__.py` (`__version__`), with a `## <version> ` heading in `CHANGELOG.md`. Bump all six together.

The pytest suite needs Windows (it imports `winreg` and uses Windows paths). CI's dotnet steps only build what doesn't need `Autodesk.Inventor.Interop.dll`; the rest needs Inventor installed.

Pocket planner speed and layout regression (not in CI):

```
uv run python tests/pocket_baseline.py check     # compare with tests/pocket_baseline.json, and time it
uv run python tests/pocket_baseline.py record    # rewrite the baseline from current code
```

When you change the pocketing on purpose:
1. Change both planners (`pocketing.py` and `addin/Pockets.cs`).
2. Run `check` and look at each DIFF: every change should be one you meant.
3. Run `record`, then `python scripts/pocket_check.py` to confirm the C# planner matches the new baseline.
4. Commit `tests/pocket_baseline.json` with the code change. CI checks C# against this file, not Python, so a stale baseline hides Python drift.

Never re-record just to make `check` pass. Record only on Windows: on another OS or shapely version, `check` can flag a plate with the same pocket and corner counts from floating-point noise.

## Check scripts (`scripts/`, all build with dotnet and sign with install_addin's `sign`)

| Script | Verifies | Needs Inventor |
| --- | --- | --- |
| `pocket_check.py [--no-sign]` | C# pocket planner matches `tests/pocket_baseline.json` | no |
| `cam_check.py [--no-sign]` | CAM recipes and the toolpath safety check | no |
| `names_check.py [library] [bare.tsv]` | part names and search on the CAD library (default `C:\Users\NoahJ\Documents\GitHub\Inventor\CADLibrary`); always signs | no |
| `icons_check.py [--no-sign]` | each ribbon icon | no |
| `auto_check.py <plate.ipt> <gap mm> [commit]` | the auto-assembler on a scratch assembly; always signs | yes, running |

`addin-test/loadcheck` loads `ShaperAddIn.dll` and JIT-compiles every method, to find what stops Inventor activating it. `addin-test/readplate` exports a plate from Inventor to JSON for the baseline.

Other scripts: `store_names.py` regenerates `addin/StoreNames.cs` from the JSON in `addin-test/bin` (don't hand-edit that file). `make_icon.py` redraws `src/inventor_mcp/icon.png`.

## Build, sign and install Shaper

```
python scripts/install_addin.py [--inventor "C:\Program Files\Autodesk\Inventor 2027"] [--no-sign] [--zip]
```

- Needs the .NET 8 SDK and Inventor 2025+ installed (builds against its interop DLL; `-p:InventorDir=` picks the version, default is the newest found).
- Installs to `%APPDATA%\Autodesk\ApplicationPlugins\Shaper`. Restart Inventor afterwards.
- Signs only when this PC has Smart App Control, unless `--no-sign`. `--zip` always signs and writes `dist/Shaper.zip` with `Install Shaper.cmd` for teammates instead of installing.
- Signing is Azure Artifact Signing: needs `dotnet tool install --global sign --prerelease` and `az login` as someone with the Artifact Signing Certificate Profile Signer role. The account names in the script are not secrets.
- Users get Shaper from the README's install line (`install.ps1` → `inventor-mcp install`), which copies the signed add-in from the release wheel into the same `ApplicationPlugins\Shaper` folder. The README's other install routes (extension, plugin, manual) don't include Shaper.
- So on a PC running the installed release (Noah's laptop), `install_addin.py` replaces the release's Shaper with your dev build. Ask before installing there.
- Add-in log: `%LOCALAPPDATA%\Shaper\addin.log` (the `.pdb` ships so it has line numbers).

## Packaging and release

- `python scripts/build_release.py`: builds and signs Shaper, copies it into `src/inventor_mcp/shaper_addin/` (gitignored) and writes the wheel to `dist/`. Needs Inventor and `az login`, so it runs on a team PC, not in GitHub Actions. Uses `uv build`, which leaves `.venv` alone.
- `python scripts/package.py [plugin|chatgpt|mcpb]`: Claude plugin, ChatGPT/Codex zip and a local `.mcpb` into `dist/`. Fails on a version mismatch.
- Pushing a `v*` tag runs `release.yml`: packs the `.mcpb` and the two plugins and attaches them to the GitHub release. The wheel from `build_release.py` is uploaded separately. `install.ps1` installs the latest release's wheel.

## Where things live on the user's PC

- Claude Desktop is a store app, so its config isn't in `%APPDATA%\Claude`. `installer.desktop_configs()` looks in `%LOCALAPPDATA%\Claude-Data\claude_*\claude_desktop_config.json` (current store app), then `%LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\Claude\` (older store app), then `%APPDATA%\Claude\`.
- Claude Code config: `~/.claude.json`.
- Server settings: env vars first, then `%LOCALAPPDATA%\inventor-mcp\settings.json` (`enable_scripting`, `launch_inventor`, `adsk`). Code execution (`INVENTOR_MCP_ENABLE_SCRIPTING`) is off by default; leave it off.
- Shaper settings and caches: `%LOCALAPPDATA%\Shaper`.
