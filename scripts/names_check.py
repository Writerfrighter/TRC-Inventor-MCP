"""Build addin-test (part names self-check), sign it (Smart App Control), run it on the CAD library.
    python scripts/names_check.py [library root] [bare.tsv]   # bare.tsv: every part still named only by SKU
"""
import os
import subprocess
import sys

sys.path.insert(0, os.path.dirname(__file__))
from install_addin import REPO, sign  # noqa: E402

lib = sys.argv[1] if len(sys.argv) > 1 else r"C:\Users\NoahJ\Documents\GitHub\Inventor\CADLibrary"
out = os.path.join(REPO, "addin-test", "bin", "check")
subprocess.run(["dotnet", "build", os.path.join(REPO, "addin-test", "NamesTest.csproj"), "-c", "Release", "-o", out], check=True)
sign(os.path.join(out, "NamesTest.dll"))
sys.exit(subprocess.run(["dotnet", os.path.join(out, "NamesTest.dll"), lib] + sys.argv[2:3]).returncode)
