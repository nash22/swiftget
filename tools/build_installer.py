#!/usr/bin/env python3
"""Builds SwiftGet-<version>-<arch>-setup.exe from a `dotnet publish` folder with NSIS (makensis).

    python tools/build_installer.py --stage out/SwiftGet --version 3.0.0 --arch x64 --out out/SwiftGet-3.0.0-x64-setup.exe

The file lists are generated, so the uninstaller removes exactly the files it installed (the install folder may be
one the user picked and may hold other files). Files under Tools/ (yt-dlp, ffmpeg) are an optional section.
"""
import argparse
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SCRIPT = ROOT / "installer" / "SwiftGet.nsi"


def nsis_path(p: str) -> str:
    return p.replace("/", "\\")


def collect(stage: Path):
    main, tools = [], []
    for path in sorted(stage.rglob("*")):
        if not path.is_file():
            continue
        rel = path.relative_to(stage).as_posix()
        if rel in ("portable", "portable.txt") or rel.startswith("data/"):
            continue  # left over from a portable test run
        (tools if rel.lower().startswith("tools/") else main).append(rel)
    return main, tools


def install_lines(files, stage: Path):
    lines, current = [], None
    for rel in files:
        folder = os.path.dirname(rel)
        if folder != current:
            sub = "\\" + nsis_path(folder) if folder else ""
            lines.append(f'  SetOutPath "$INSTDIR{sub}"')
            current = folder
        lines.append(f'  File "{nsis_path(str(stage / rel))}"')
    return lines


def uninstall_lines(files):
    lines = [f'  Delete "$INSTDIR\\{nsis_path(rel)}"' for rel in files]
    folders = set()
    for rel in files:
        d = os.path.dirname(rel)
        while d:
            folders.add(d)
            d = os.path.dirname(d)
    # Deepest first; RMDir without /r only removes empty folders.
    for d in sorted(folders, key=lambda f: (-f.count("/"), f)):
        lines.append(f'  RMDir "$INSTDIR\\{nsis_path(d)}"')
    return lines


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--stage", required=True, help="the dotnet publish output folder")
    ap.add_argument("--version", required=True)
    ap.add_argument("--arch", choices=["x64", "arm64"], default="x64")
    ap.add_argument("--out", required=True)
    ap.add_argument("--makensis", default=shutil.which("makensis") or r"C:\Program Files (x86)\NSIS\makensis.exe")
    a = ap.parse_args()

    stage = Path(a.stage).resolve()
    for needed in ("SwiftGet.exe", "swiftget-cli.exe", "Assets/SwiftGet.ico"):
        if not (stage / needed).is_file():
            sys.exit(f"{needed} is missing from {stage}")
    main_files, tools = collect(stage)
    if "Uninstall.exe" in main_files:
        main_files.remove("Uninstall.exe")

    with tempfile.TemporaryDirectory() as lists:
        Path(lists, "main_install.nsh").write_text("\n".join(install_lines(main_files, stage)) + "\n", encoding="utf-8")
        tools_lines = install_lines(tools, stage) or ['  DetailPrint "No video tools in this build."']
        Path(lists, "tools_install.nsh").write_text("\n".join(tools_lines) + "\n", encoding="utf-8")
        Path(lists, "uninstall.nsh").write_text("\n".join(uninstall_lines(main_files + tools)) + "\n", encoding="utf-8")
        out = Path(a.out).resolve()
        out.parent.mkdir(parents=True, exist_ok=True)
        cmd = [a.makensis, "-V2", "-INPUTCHARSET", "UTF8", f"-DVERSION={a.version}", f"-DARCH={a.arch}",
               f"-DSTAGE={nsis_path(str(stage))}", f"-DOUTFILE={nsis_path(str(out))}", f"-DLISTS={nsis_path(lists)}",
               str(SCRIPT)]
        subprocess.run(cmd, check=True)
    print(f"{out} ({out.stat().st_size / 1e6:.1f} MB): {len(main_files)} files, {len(tools)} video tools")


if __name__ == "__main__":
    main()
