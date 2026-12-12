"""Build addin-test/icons, sign it (Smart App Control), and run it: prints each ribbon icon's result."""
import os
import subprocess
import sys

sys.path.insert(0, os.path.dirname(__file__))
from install_addin import REPO, sign  # noqa: E402

out = os.path.join(REPO, "addin-test", "icons", "bin", "check")
subprocess.run(["dotnet", "build", os.path.join(REPO, "addin-test", "icons"), "-c", "Release", "-o", out], check=True)
if "--no-sign" not in sys.argv:
    sign(os.path.join(out, "IconsTest.dll"))
sys.exit(subprocess.run(["dotnet", os.path.join(out, "IconsTest.dll")]).returncode)
