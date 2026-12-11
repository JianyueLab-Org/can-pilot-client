"""Build the native X-Plane plugin from native/xplane-plugin and pack native/XPC_for_CAN-plugin.zip.

    python tools/package-xplane-plugin.py --sdk C:/SDK/XPSDK430        build win.xpl with CMake, then pack
    python tools/package-xplane-plugin.py --win-xpl path/to/win.xpl     pack an already built win.xpl

macOS and Linux builds of the same plugin (64/mac.xpl, 64/lin.xpl) are added with --mac-xpl / --lin-xpl.
--add-only adds them to the committed archive without rebuilding win.xpl.
This is a build-time helper; Python is not needed to run the client.
"""
import argparse
import os
import subprocess
from pathlib import Path
import zipfile

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "native" / "xplane-plugin"
BUILD = SOURCE / "build"
OUTPUT = ROOT / "native" / "XPC_for_CAN-plugin.zip"


def build_windows(sdk: Path) -> Path:
    subprocess.run(["cmake", "-S", str(SOURCE), "-B", str(BUILD), "-A", "x64", f"-DXPLANE_SDK={sdk}"], check=True)
    subprocess.run(["cmake", "--build", str(BUILD), "--config", "Release"], check=True)
    return BUILD / "Release" / "win.xpl"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--sdk", type=Path, default=os.environ.get("XPLANE_SDK"),
                        help="X-Plane SDK root, to build win.xpl (default: $XPLANE_SDK)")
    parser.add_argument("--win-xpl", type=Path, help="Already built Windows plugin, stored as XPC_for_CAN/64/win.xpl")
    parser.add_argument("--mac-xpl", type=Path, help="macOS build of the plugin, stored as XPC_for_CAN/64/mac.xpl")
    parser.add_argument("--lin-xpl", type=Path, help="Linux build of the plugin, stored as XPC_for_CAN/64/lin.xpl")
    parser.add_argument("--add-only", action="store_true",
                        help="Add --mac-xpl / --lin-xpl to the existing native/XPC_for_CAN-plugin.zip")
    args = parser.parse_args()
    extra = {}
    if args.mac_xpl:
        extra["XPC_for_CAN/64/mac.xpl"] = args.mac_xpl.read_bytes()
    if args.lin_xpl:
        extra["XPC_for_CAN/64/lin.xpl"] = args.lin_xpl.read_bytes()
    if args.add_only:
        if not extra:
            raise SystemExit("--add-only needs --mac-xpl and/or --lin-xpl")
        with zipfile.ZipFile(OUTPUT) as existing:
            entries = {name: existing.read(name) for name in existing.namelist() if name not in extra}
        with zipfile.ZipFile(OUTPUT, "w", zipfile.ZIP_DEFLATED) as output:
            for name, data in {**entries, **extra}.items():
                output.writestr(name, data)
        print(OUTPUT)
        return
    if args.win_xpl:
        win = args.win_xpl
    elif args.sdk:
        win = build_windows(Path(args.sdk))
    else:
        raise SystemExit("Give --sdk (or set XPLANE_SDK) to build win.xpl, or --win-xpl to pack a built one")
    with zipfile.ZipFile(OUTPUT, "w", zipfile.ZIP_DEFLATED) as output:
        output.writestr("XPC_for_CAN/64/win.xpl", win.read_bytes())
        for name, binary in extra.items():
            output.writestr(name, binary)
        for name in ("Doc8643.txt", "related.txt"):
            output.write(SOURCE / "LegacyData" / name, f"XPC_for_CAN/LegacyData/{name}")
        output.write(ROOT / "native" / "XPLANE-NOTICES.md", "XPC_for_CAN/NOTICES.md")
    print(OUTPUT)


if __name__ == "__main__":
    main()
