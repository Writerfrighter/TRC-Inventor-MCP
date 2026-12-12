"""Build the Shaper Inventor add-in and install it for this Windows user.

    python scripts/install_addin.py [--inventor "C:\\Program Files\\Autodesk\\Inventor 2027"] [--no-sign] [--zip]

--zip builds and signs as usual but writes dist/Shaper.zip instead of installing: a release for
teammates, who extract it into %APPDATA%\\Autodesk\\ApplicationPlugins (so Shaper\\Shaper.addin lands
there) and restart Inventor. No SDK, repo or Azure login needed on their side.

Needs the .NET 8 SDK. Restart Inventor afterwards; a "Shaper" tab appears in assemblies.
Works while Inventor is running: the loaded DLL is renamed out of the way, not overwritten.

Signing: Windows Smart App Control blocks unsigned DLLs it hasn't seen, so ShaperAddIn.dll is
signed with Azure Artifact Signing before it is installed. Needs the `sign` tool
(dotnet tool install --global sign --prerelease), `az login` as someone with the
"Artifact Signing Certificate Profile Signer" role on the account below. Without Smart App
Control (most PCs), --no-sign installs an unsigned build.
"""

from __future__ import annotations

import argparse
import glob
import os
import shutil
import subprocess
import time
import zipfile

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# Azure Artifact Signing account and certificate profile (not secrets: access is by Azure login)
SIGN_ENDPOINT = "https://wus2.codesigning.azure.net/"
SIGN_ACCOUNT = "TrcShaper"
SIGN_PROFILE = "ShaperPublic"


def sign(path):
    tool = shutil.which("sign") or os.path.expandvars(r"%USERPROFILE%\.dotnet\tools\sign.exe")
    if not os.path.exists(tool):
        raise SystemExit("The `sign` tool isn't installed: dotnet tool install --global sign --prerelease "
                         "(or pass --no-sign if this PC doesn't have Smart App Control).")
    subprocess.run([tool, "code", "artifact-signing", os.path.basename(path), "-b", os.path.dirname(path),
                    "-ase", SIGN_ENDPOINT, "-asa", SIGN_ACCOUNT, "-ascp", SIGN_PROFILE, "-act", "azure-cli",
                    "-d", "Shaper Inventor add-in", "-u", "https://github.com/Writerfrighter/TRC-Inventor-MCP",
                    "-v", "warning"], check=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--inventor", default=r"C:\Program Files\Autodesk\Inventor 2027")
    ap.add_argument("--no-sign", action="store_true", help="install unsigned (PCs without Smart App Control)")
    ap.add_argument("--zip", action="store_true", help="write dist/Shaper.zip for teammates instead of installing")
    args = ap.parse_args()

    out = os.path.join(REPO, "addin", "bin", "out")
    subprocess.run(["dotnet", "build", os.path.join(REPO, "addin", "ShaperAddIn.csproj"), "-c", "Release",
                    "-o", out, f"-p:InventorDir={args.inventor}"], check=True)
    if not args.no_sign:
        sign(os.path.join(out, "ShaperAddIn.dll"))   # before copying: never install a half-signed build
    files = [f for f in os.listdir(out) if f.endswith(".dll") and not f.startswith("Autodesk.")]
    ship = files + ["ShaperAddIn.deps.json", "Shaper.addin", "ShaperAddIn.pdb"]   # pdb: line numbers in addin.log

    if args.zip:
        path = os.path.join(REPO, "dist", "Shaper.zip")
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
            for name in ship:
                z.write(os.path.join(out, name), "Shaper/" + name)
        print(f"Wrote {path}. Teammates: extract into %APPDATA%\\Autodesk\\ApplicationPlugins, restart Inventor.")
        return

    dest = os.path.join(os.environ["APPDATA"], "Autodesk", "ApplicationPlugins", "Shaper")
    os.makedirs(dest, exist_ok=True)
    for old in glob.glob(os.path.join(dest, "*.old*")):
        try:
            os.remove(old)
        except OSError:
            pass  # still loaded by a running Inventor; goes next time
    # A running Inventor locks the loaded DLLs: rename them out of the way, never overwrite.
    stamp = time.strftime("%Y%m%d%H%M%S")
    for name in ship:
        target = os.path.join(dest, name)
        if os.path.exists(target):
            os.rename(target, target + ".old" + stamp)
    for name in ship:
        shutil.copy2(os.path.join(out, name), dest)
    stale = os.path.join(dest, "python.txt")  # from the Python-based pockets, no longer used
    if os.path.exists(stale):
        os.remove(stale)
    print(f"Installed to {dest}. Restart Inventor.")


if __name__ == "__main__":
    main()
