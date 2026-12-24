"""Check Shaper's CAM recipes and its toolpath safety check: build addin-test/cam, sign it
(Smart App Control blocks unsigned new programs; uses install_addin's signing), run it.
    python scripts/cam_check.py [--no-sign]
"""
import os
import subprocess
import sys

sys.path.insert(0, os.path.dirname(__file__))
from install_addin import REPO, sign  # noqa: E402

out = os.path.join(REPO, "addin-test", "cam", "bin", "check")
subprocess.run(["dotnet", "build", os.path.join(REPO, "addin-test", "cam"), "-c", "Release", "-o", out], check=True)
if "--no-sign" not in sys.argv:
    sign(os.path.join(out, "CamTest.dll"))
sys.exit(subprocess.run(["dotnet", os.path.join(out, "CamTest.dll")]).returncode)
