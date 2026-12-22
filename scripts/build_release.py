"""Build the release wheel: the MCP server with the signed Shaper add-in inside.

    python scripts/build_release.py      ->  dist/inventor_mcp-<version>-py3-none-any.whl

Needs Inventor installed (the add-in builds against its interop DLL) and `az login` for signing,
so it runs on a team PC, not in GitHub Actions. Teammates then run:

    uv tool install <wheel or its release URL>
    inventor-mcp install
"""

import glob
import os
import shutil
import subprocess

from install_addin import REPO, build

out, ship = build(signed=True)
pkg = os.path.join(REPO, "src", "inventor_mcp", "shaper_addin")
shutil.rmtree(pkg, ignore_errors=True)
os.makedirs(pkg)
for name in ship:
    shutil.copy2(os.path.join(out, name), pkg)
dist = os.path.join(REPO, "dist")
for old in glob.glob(os.path.join(dist, "inventor_mcp-*.whl")):
    os.remove(old)
subprocess.run(["uv", "build", "--wheel", "--out-dir", dist, REPO], check=True)   # isolated build env: leaves .venv alone
wheel = glob.glob(os.path.join(dist, "inventor_mcp-*.whl"))[0]
print(f"\n{wheel}\n\nInstall:\n    uv tool install {wheel}\n    inventor-mcp install")
