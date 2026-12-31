"""Build or verify the self-contained CIM amd64 Debian package against a Linux publish."""

import argparse
import gzip
import hashlib
import io
import json
import os
import re
import struct
import sys
import tarfile
import tempfile
import zlib
from pathlib import Path, PurePosixPath

sys.dont_write_bytecode = True
import publish

VERSION = publish.VERSION
NAME = f"CIM-{VERSION}-linux-x64.deb"
LAUNCHER = b'#!/bin/sh\nexec /usr/lib/cim/CIM.Desktop "$@"\n'
DESKTOP = """[Desktop Entry]
Type=Application
Name=CIM LAN Chat
Name[zh]=CIM 局域网聊天
Name[zh_CN]=CIM 局域网聊天
Comment=Chat and share files on the local network
Comment[zh]=在局域网内聊天、传文件和开会
TryExec=/usr/bin/cim
Exec=/usr/bin/cim
Icon=cim
Terminal=false
Categories=Network;InstantMessaging;
""".encode()


def icons():
    # CIM.ico already contains PNGs. Keep their original transparency and pixel sizes.
    ico = (publish.ROOT / "src/CIM.Desktop/Images/CIM.ico").read_bytes()
    reserved, kind, count = struct.unpack_from("<HHH", ico)
    if (reserved, kind) != (0, 1):
        raise ValueError("Invalid CIM.ico")
    result = {}
    for i in range(count):
        w, h, size, offset = struct.unpack_from("<BB6xII", ico, 6 + 16 * i)
        if w != h or (w or 256) not in (16, 24, 32, 48, 64, 96, 128, 256):
            continue
        pixels = w or 256
        png = ico[offset:offset + size]
        if (len(png) != size or not png.startswith(b"\x89PNG\r\n\x1a\n") or
                struct.unpack_from(">II", png, 16) != (pixels, pixels)):
            raise ValueError(f"Invalid {pixels}px PNG in CIM.ico")
        result[f"usr/share/icons/hicolor/{pixels}x{pixels}/apps/cim.png"] = png
    if "usr/share/icons/hicolor/256x256/apps/cim.png" not in result:
        raise ValueError("Missing 256px CIM icon")
    return result


def payload(folder):
    publish.check_path(folder)
    files = {p.relative_to(folder).as_posix(): p for p in publish.contents(folder) if p.is_file()}
    publish.validate_publish(folder, "linux-x64", "CIM.Desktop")
    # Do not ship stale binaries or user data from a previously launched portable copy.
    manifest = json.loads((folder / "CIM.Desktop.deps.json").read_text(encoding="utf-8-sig"))
    target = manifest["targets"][manifest["runtimeTarget"]["name"]]
    expected = {PurePosixPath(name).name for library in target.values()
                for section in ("native", "runtime") for name in library.get(section, {})}
    expected.update({"CIM.Desktop", "CIM.Desktop.runtimeconfig.json", "CIM.Desktop.deps.json",
                     "libvlc/LGPL-2.1.txt", "libvlc/VideoLAN.txt"})
    for name in ("FFmpeg.AutoGen.txt", "SharpGenTools.txt", "Vortice.Windows.txt", "Vortice.Mathematics.txt"):
        notice = f"licenses/{name}"
        expected.add(notice)
        if notice not in files or files[notice].read_bytes() != (publish.ROOT / "packaging" / notice).read_bytes():
            raise ValueError(f"Missing or modified third-party notice: {notice}")
    if files.keys() != expected:
        raise ValueError("Linux publish differs from its dependency list. Republish into a clean directory.")
    for name, path in files.items():
        if name in ("CIM.Desktop", "createdump") or name.endswith(".so"):
            with path.open("rb") as stream:
                head = stream.read(20)
            if head[:6] != b"\x7fELF\x02\x01" or head[18:20] != b"\x3e\x00":
                raise ValueError(f"Expected an x86-64 ELF file for {name}")
    return {**{f"usr/lib/cim/{name}": path for name, path in files.items()},
            "usr/bin/cim": LAUNCHER, "usr/share/applications/cim.desktop": DESKTOP,
            "usr/share/doc/cim/copyright": publish.ROOT / "LICENSE", **icons()}


def stream_of(source):
    return source.open("rb") if isinstance(source, Path) else io.BytesIO(source)


def entries(files):
    names = set(files)
    for name in files:
        names.update(str(parent) for parent in PurePosixPath(name).parents if str(parent) != ".")
    executables = {"usr/bin/cim", "usr/lib/cim/CIM.Desktop", "usr/lib/cim/createdump"}
    for name in sorted(names):
        source = files.get(name)
        info = tarfile.TarInfo("./" + name)
        info.uname = info.gname = "root"
        info.mode = 0o755 if source is None or name in executables else 0o644
        if source is None:
            info.type = tarfile.DIRTYPE
        else:
            info.size = source.stat().st_size if isinstance(source, Path) else len(source)
        yield info, source


def metadata(files):
    checksums = []
    installed = 0
    for info, source in entries(files):
        if info.isdir():
            installed += 1
            continue
        installed += (info.size + 1023) // 1024
        # The Debian md5sums index is for dpkg -V. Verification below compares actual file bytes.
        digest = hashlib.md5(usedforsecurity=False)
        with stream_of(source) as stream:
            while chunk := stream.read(1024 * 1024):
                digest.update(chunk)
        checksums.append(f"{digest.hexdigest()}  {info.name[2:]}\n")
    control = f"""Package: cim
Version: {VERSION}
Architecture: amd64
Section: net
Priority: optional
Maintainer: CIM maintainers <zengcheng-dev@users.noreply.github.com>
Homepage: https://github.com/zengcheng-dev/CIM
Installed-Size: {installed}
Depends: libc6 (>= 2.27), libgcc-s1, libstdc++6, libgssapi-krb5-2, ca-certificates, tzdata,
 libssl3 | libssl3t64, libicu72 | libicu76 | libicu70 | libicu74 | libicu78,
 libx11-6, libice6, libsm6, libfontconfig1, libxrandr2, libxi6, libxrender1, libxext6, xdg-utils
Recommends: fonts-noto-cjk, libgl1
Description: CIM local network chat and file sharing
 Chat, transfer files and join meetings on the same local network.
 Includes the .NET runtime. No central server is required.
"""
    return {"control": control.encode(), "md5sums": "".join(checksums).encode()}


def ar_header(name, size):
    # Debian uses the common ar format with 60-byte headers, even padding and no long names.
    return f"{name + '/':<16}{0:<12}{0:<6}{0:<6}{'100644':<8}{size:<10}\x60\n".encode("ascii")


def write_deb(path, files):
    with path.open("wb") as package:
        package.write(b"!<arch>\n" + ar_header("debian-binary", 4) + b"2.0\n")
        for name, contents in (("control.tar.gz", metadata(files)), ("data.tar.gz", files)):
            start = package.tell()
            package.write(bytes(60))
            with gzip.GzipFile(filename="", fileobj=package, mode="wb", mtime=0, compresslevel=6) as gz:
                with tarfile.open(fileobj=gz, mode="w", format=tarfile.USTAR_FORMAT) as tar:
                    for info, source in entries(contents):
                        if info.isdir():
                            tar.addfile(info)
                        else:
                            with stream_of(source) as stream:
                                tar.addfile(info, stream)
            size = package.tell() - start - 60
            package.seek(start)
            package.write(ar_header(name, size))
            package.seek(0, os.SEEK_END)
            if size % 2:
                package.write(b"\n")


class Member:
    """Bound gzip reads to one ar member without buffering the whole compressed runtime."""

    def __init__(self, package, size):
        self.package, self.remaining = package, size

    def read(self, size=-1):
        chunk = self.package.read(self.remaining if size < 0 else min(self.remaining, size))
        self.remaining -= len(chunk)
        return chunk


def verify_tar(gz, contents):
    for info, source in entries(contents):
        # Exact USTAR headers also verify type, uid, gid, permissions and path.
        if gz.read(tarfile.BLOCKSIZE) != info.tobuf(tarfile.USTAR_FORMAT):
            raise ValueError(f"Incorrect tar entry {info.name}")
        if info.isfile():
            with stream_of(source) as original:
                while chunk := original.read(1024 * 1024):
                    if gz.read(len(chunk)) != chunk:
                        raise ValueError(f"Payload mismatch for {info.name}")
            pad = -info.size % tarfile.BLOCKSIZE
            if gz.read(pad) != bytes(pad):
                raise ValueError(f"Incorrect file padding for {info.name}")
    # Two zero blocks terminate a tar, even if they straddle the last record boundary.
    end = 2 * tarfile.BLOCKSIZE
    end += -(gz.tell() + end) % tarfile.RECORDSIZE
    if gz.read(end + 1) != bytes(end):
        raise ValueError("Invalid tar terminator")


def verify(path, files):
    with path.open("rb") as package:
        prefix = b"!<arch>\n" + ar_header("debian-binary", 4) + b"2.0\n"
        if package.read(len(prefix)) != prefix:
            raise ValueError("Not a CIM Debian package")
        for name, contents in (("control.tar.gz", metadata(files)), ("data.tar.gz", files)):
            header = package.read(60)
            size = int(header[48:58])
            if header != ar_header(name, size) or not 0 < size <= path.stat().st_size - package.tell():
                raise ValueError(f"Invalid ar member {name}")
            member = Member(package, size)
            with gzip.GzipFile(fileobj=member, mode="rb") as gz:
                verify_tar(gz, contents)
            if member.remaining or size % 2 and package.read(1) != b"\n":
                raise ValueError(f"Incomplete ar member {name}")
        if package.read(1):
            raise ValueError("Unexpected ar member")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input-dir", type=Path, default=publish.OUT / "linux-x64")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--output-dir", type=Path)
    mode.add_argument("--verify", type=Path, metavar="PACKAGE")
    args = parser.parse_args()
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", VERSION):
        raise ValueError("Invalid release version")
    folder = Path(os.path.abspath(args.input_dir))
    files = payload(folder)
    if args.verify:
        output = args.verify
        verify(output, files)
    else:
        output = Path(os.path.abspath(args.output_dir)) / NAME
        publish.check_path(output)
        if output.is_relative_to(folder):
            raise ValueError("Keep packages outside the Linux publish directory")
        output.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=output.parent, prefix=".deb-") as stage:
            draft = Path(stage) / NAME
            write_deb(draft, files)
            verify(draft, files)
            draft.replace(output)
    print(f"Verified cim {VERSION} amd64  {output} ({output.stat().st_size / 1024**2:.1f} MiB)")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, EOFError, tarfile.TarError, struct.error, zlib.error) as error:
        sys.exit(f"Debian package verification failed. {error}")
