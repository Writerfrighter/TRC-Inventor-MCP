"""Check the C# pocket planner (Shaper) against the Python one: build addin-test/pockets, sign it
(Smart App Control blocks unsigned new programs; uses install_addin's signing), run it on
tests/pocket_baseline.json.    python scripts/pocket_check.py [--no-sign]
"""
import os
import subprocess
import sys

sys.path.insert(0, os.path.dirname(__file__))
from install_addin import REPO, sign  # noqa: E402

out = os.path.join(REPO, "addin-test", "pockets", "bin", "check")
subprocess.run(["dotnet", "build", os.path.join(REPO, "addin-test", "pockets"), "-c", "Release", "-o", out], check=True)
if "--no-sign" not in sys.argv:
    sign(os.path.join(out, "PocketsTest.dll"))
sys.exit(subprocess.run(["dotnet", os.path.join(out, "PocketsTest.dll"), os.path.join(REPO, "tests", "pocket_baseline.json")]).returncode)
