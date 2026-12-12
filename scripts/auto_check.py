"""Build addin-test/auto (Shaper's auto-assembler, out of process), sign it, and run it on a
scratch assembly of two copies of a plate. Needs Inventor running.
    python scripts/auto_check.py <plate.ipt> <gap mm> [commit]
"""
import os
import subprocess
import sys

sys.path.insert(0, os.path.dirname(__file__))
from install_addin import REPO, sign  # noqa: E402

out = os.path.join(REPO, "addin-test", "auto", "bin", "check")
subprocess.run(["dotnet", "build", os.path.join(REPO, "addin-test", "auto"), "-c", "Release", "-o", out], check=True)
sign(os.path.join(out, "AutoTest.dll"))
sys.exit(subprocess.run(["dotnet", os.path.join(out, "AutoTest.dll")] + sys.argv[1:]).returncode)
