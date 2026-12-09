#!/usr/bin/env python3
import argparse
import os
from pathlib import Path
import plistlib
import re
import shutil
import stat
import struct
import zipfile


APP = "VibeVoidge.app"
UNSIGNED = {
    "Contents/Info.plist": 0o644,
    "Contents/MacOS/VoiceBridge": 0o755,
    "Contents/Resources/VoiceBridge.icns": 0o644,
    "Contents/Resources/LICENSE.txt": 0o644,
    "Contents/Resources/THIRD_PARTY_NOTICES.txt": 0o644,
    "Contents/Resources/LICENSE-Go.txt": 0o644,
}
SIGNED = {
    **UNSIGNED,
    "Contents/_CodeSignature/CodeResources": 0o644,
    "Contents/CodeResources": 0o644,
}
MAX_ARCHIVE_BYTES = 256 * 1024 * 1024
CPU = {"amd64": 0x01000007, "arm64": 0x0100000C}


def check_app(app, version, arch):
    with (app / "Contents/Info.plist").open("rb") as source:
        plist = plistlib.load(source)
    properties = {
        "CFBundleShortVersionString": version,
        "CFBundleIdentifier": "com.yuyin.voicebridge.mac",
        "CFBundleExecutable": "VoiceBridge",
        "CFBundlePackageType": "APPL",
    }
    if any(plist.get(key) != value for key, value in properties.items()):
        raise ValueError("Unexpected application identity or version in Info.plist")
    with (app / "Contents/MacOS/VoiceBridge").open("rb") as source:
        header = source.read(16)
    if len(header) != 16:
        raise ValueError("Missing Mach-O executable header")
    magic, cpu, _, binary_type = struct.unpack("<4I", header)
    if (magic, cpu, binary_type) != (0xFEEDFACF, CPU[arch], 2):
        raise ValueError(f"Expected a runnable {arch} Mach-O binary")


def extract(archive_path, destination, expected, version, arch):
    if not 0 < archive_path.stat().st_size <= MAX_ARCHIVE_BYTES:
        raise ValueError("Unsupported compressed archive size")
    entries = {f"{APP}/{name}": mode for name, mode in expected.items()}
    with zipfile.ZipFile(archive_path) as archive:
        members = archive.infolist()
        if len(members) != len(entries) or {member.filename for member in members} != set(entries):
            raise ValueError("Archive must contain exactly the canonical application files")
        if sum(member.file_size for member in members) > MAX_ARCHIVE_BYTES:
            raise ValueError("Expanded archive exceeds the size limit")
        for member in members:
            mode = member.external_attr >> 16
            if member.create_system != 3 or mode != stat.S_IFREG | entries[member.filename] or member.file_size == 0:
                raise ValueError(f"Unexpected file type, mode, or size: {member.filename}")
        app = destination / APP
        app.mkdir()
        for member in members:
            file_path = destination / member.filename
            file_path.parent.mkdir(parents=True, exist_ok=True)
            with archive.open(member) as source, file_path.open("xb") as target:
                shutil.copyfileobj(source, target)
            file_path.chmod(entries[member.filename])
        check_app(app, version, arch)


def pack(app, archive_path, version, arch):
    if app.name != APP or app.is_symlink() or not app.is_dir():
        raise ValueError(f"Expected an installed {APP} directory")
    total = 0
    for name in SIGNED:
        file = app / name
        if file.is_symlink() or not file.is_file() or file.resolve() != app.resolve() / name:
            raise ValueError(f"Missing regular signed application file: {name}")
        size = file.stat().st_size
        if not size:
            raise ValueError(f"Empty application file: {name}")
        total += size
    if total > MAX_ARCHIVE_BYTES:
        raise ValueError("Expanded application exceeds the size limit")
    check_app(app, version, arch)
    with zipfile.ZipFile(archive_path, "x", compression=zipfile.ZIP_DEFLATED) as archive:
        for relative, mode in SIGNED.items():
            member = zipfile.ZipInfo(f"{APP}/{relative}")
            member.create_system = 3
            member.external_attr = (stat.S_IFREG | mode) << 16
            member.compress_type = zipfile.ZIP_DEFLATED
            with (app / relative).open("rb") as source, archive.open(member, "w") as target:
                shutil.copyfileobj(source, target)
    if os.stat(archive_path).st_size > MAX_ARCHIVE_BYTES:
        raise ValueError("Compressed archive exceeds the size limit")


def main():
    parser = argparse.ArgumentParser(description="Pack or extract the canonical Vibe Voidge macOS ZIP")
    parser.add_argument("action", choices=("extract-unsigned", "extract-signed", "pack-signed"))
    parser.add_argument("archive", type=Path)
    parser.add_argument("directory", type=Path)
    parser.add_argument("version")
    parser.add_argument("arch", choices=CPU)
    args = parser.parse_args()
    if not re.fullmatch(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)", args.version):
        parser.error("version must have three numeric components")
    try:
        if args.action == "pack-signed":
            pack(args.directory / APP, args.archive, args.version, args.arch)
        else:
            expected = UNSIGNED if args.action == "extract-unsigned" else SIGNED
            extract(args.archive, args.directory, expected, args.version, args.arch)
    except (ValueError, OSError, zipfile.BadZipFile) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
