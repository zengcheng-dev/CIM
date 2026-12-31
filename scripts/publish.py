"""Build self-contained CIM application directories and portable Linux/macOS archives."""

import argparse
import json
import os
import plistlib
import re
import shutil
import stat
import subprocess
import tarfile
import tempfile
import zipfile
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
VERSION = ET.parse(ROOT / "Directory.Build.props").findtext("PropertyGroup/Version", "").strip()
TARGET_FRAMEWORK = ET.parse(ROOT / "Directory.Build.props").findtext("PropertyGroup/TargetFramework", "").strip()
OUT = ROOT / "artifacts"
TARGETS = ("win-x64", "linux-x64", "osx-arm64", "osx-x64", "linux-arm64", "win-arm64")


def check_path(path: Path) -> None:
    # A Windows junction can redirect a directory even when is_symlink() is false.
    if (path.is_symlink() or path.resolve() != path or
            (os.name == "nt" and path.exists() and path.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)):
        raise ValueError(f"Refusing redirected output path: {path}")


def contents(folder: Path):
    for path in sorted(folder.iterdir()):
        check_path(path)
        if "\\" in path.name or ":" in path.name or not (path.is_dir() or path.is_file()):
            raise ValueError(f"Unsupported publish entry: {path}")
        yield path
        if path.is_dir():
            yield from contents(path)


def validate_publish(folder: Path, rid: str, launcher: str) -> None:
    # Detect accidental framework-dependent or single-file builds before replacing a release.
    platform = rid.split("-")[0]
    prefix, extension = {"win": ("", ".dll"), "osx": ("lib", ".dylib"), "linux": ("lib", ".so")}[platform]
    required = [launcher, "CIM.Desktop.dll", "CIM.Desktop.deps.json", "CIM.Desktop.runtimeconfig.json",
                "CIM.Core.dll", "CIM.Infrastructure.dll", "System.Private.CoreLib.dll"]
    required.extend(prefix + name + extension for name in ("hostfxr", "hostpolicy", "coreclr", "e_sqlite3"))
    required.extend(name + extension for name in ("libSkiaSharp", "libHarfBuzzSharp"))
    if platform == "osx":
        required.append("libAvaloniaNative.dylib")
    for name in required:
        path = folder / name
        if not path.is_file() or not path.stat().st_size:
            raise ValueError(f"Missing or empty {rid} publish file: {name}")
    runtime = json.loads((folder / "CIM.Desktop.runtimeconfig.json").read_text(encoding="utf-8-sig"))["runtimeOptions"]
    if runtime["tfm"] != TARGET_FRAMEWORK or not any(
        fw["name"] == "Microsoft.NETCore.App" and "net" + ".".join(fw["version"].split(".")[:2]) == TARGET_FRAMEWORK
        for fw in runtime.get("includedFrameworks", [])
    ):
        raise ValueError(f"Expected self-contained {TARGET_FRAMEWORK} runtime for {rid}")
    deps = json.loads((folder / "CIM.Desktop.deps.json").read_text(encoding="utf-8-sig"))
    if not deps["runtimeTarget"]["name"].endswith("/" + rid) or f"CIM.Desktop/{VERSION}" not in deps["libraries"]:
        raise ValueError(f"Expected CIM {VERSION} for {rid} in the published dependency manifest")


def unix_mode(path: Path) -> int:
    # Windows checkouts do not retain executable bits for Unix apphosts and runtime tools.
    if path.is_dir() or path.name in ("CIM.Desktop", "createdump") or path.suffix in (".dylib", ".so"):
        return 0o755
    return 0o755 if os.name != "nt" and path.stat().st_mode & 0o111 else 0o644


def mac_bundle(folder: Path, entries, archive: Path) -> None:
    info = plistlib.dumps({
        "CFBundleName": "CIM",
        "CFBundleDisplayName": "CIM",
        "CFBundleExecutable": "CIM.Desktop",
        "CFBundleIdentifier": "local.cim.desktop",
        "CFBundlePackageType": "APPL",
        "CFBundleVersion": VERSION,
        "CFBundleShortVersionString": VERSION,
        "NSHighResolutionCapable": True,
        "NSLocalNetworkUsageDescription": "CIM 需要在局域网内发现伙伴、发送消息和传输文件。",
    })
    with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
        plist = zipfile.ZipInfo("CIM.app/Contents/Info.plist")
        plist.create_system = 3
        plist.external_attr = (stat.S_IFREG | 0o644) << 16
        bundle.writestr(plist, info)
        for path in entries:
            name = "CIM.app/Contents/MacOS/" + path.relative_to(folder).as_posix()
            entry = zipfile.ZipInfo.from_file(path, name, strict_timestamps=False)
            entry.create_system = 3
            if path.is_dir():
                entry.external_attr = ((stat.S_IFDIR | 0o755) << 16) | 0x10
                bundle.writestr(entry, b"")
            else:
                entry.external_attr = (stat.S_IFREG | unix_mode(path)) << 16
                entry.compress_type = zipfile.ZIP_DEFLATED
                with path.open("rb") as source, bundle.open(entry, "w") as output:
                    shutil.copyfileobj(source, output)


def linux_bundle(folder: Path, entries, archive: Path) -> None:
    with tarfile.open(archive, "w:gz", compresslevel=1, dereference=True) as bundle:
        for path in entries:
            entry = bundle.gettarinfo(str(path), arcname=path.relative_to(folder).as_posix())
            entry.uid = entry.gid = 0
            entry.uname = entry.gname = ""
            entry.mode = unix_mode(path)
            if path.is_dir():
                bundle.addfile(entry)
            else:
                with path.open("rb") as stream:
                    bundle.addfile(entry, stream)


def publish(rid: str) -> Path:
    if rid not in TARGETS or not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", VERSION):
        raise ValueError(f"Invalid release target or version: {rid} {VERSION}")
    check_path(OUT)
    OUT.mkdir(exist_ok=True)
    destination = OUT / rid
    check_path(destination)
    launcher = "CIM.Desktop.exe" if rid.startswith("win-") else "CIM.Desktop"
    if destination.exists():
        existing = list(contents(destination))
        if existing and not (destination / launcher).is_file():
            raise ValueError(f"Not a CIM publish directory: {destination}")

    # Always publish into an empty directory. Stale files cannot enter the new archive.
    with tempfile.TemporaryDirectory(dir=OUT, prefix=f".publish-{rid}-") as temporary:
        stage = Path(temporary)
        folder = stage / rid
        subprocess.run([
            "dotnet", "publish", "src/CIM.Desktop", "-c", "Release", "-r", rid,
            "--self-contained", "true", "-p:PublishSingleFile=false", "-p:UseAppHost=true",
            "-p:PublishTrimmed=false", "-p:DebugType=None", f"-p:Version={VERSION}", "-o", str(folder),
        ], check=True, cwd=ROOT)
        check_path(folder)
        entries = list(contents(folder))
        validate_publish(folder, rid, launcher)
        archive = None
        if rid.startswith("osx-"):
            archive = stage / f"CIM-{VERSION}-{rid}.zip"
            mac_bundle(folder, entries, archive)
        elif rid.startswith("linux-"):
            archive = stage / f"CIM-{VERSION}-{rid}.tar.gz"
            linux_bundle(folder, entries, archive)

        previous = stage / "previous"
        if archive:
            check_path(OUT / archive.name)
        check_path(destination)
        check_path(previous)
        if destination.exists():
            destination.rename(previous)
        try:
            folder.rename(destination)
            if archive:
                return archive.replace(OUT / archive.name)
            return destination
        except OSError:
            if destination.exists() and not folder.exists():
                destination.rename(folder)
            if previous.exists():
                previous.rename(destination)
            raise


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("targets", nargs="+", choices=TARGETS)
    for target in dict.fromkeys(parser.parse_args().targets):
        result = publish(target)
        size = sum(p.stat().st_size for p in contents(result) if p.is_file()) if result.is_dir() else result.stat().st_size
        print(f"CIM {VERSION}  {result} ({size / 1024**2:.1f} MiB)", flush=True)
