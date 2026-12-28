#!/usr/bin/env python3
"""Check native payloads in merged publish trees and final release packages."""

import argparse
from pathlib import Path, PurePosixPath
import subprocess
import tarfile
import tempfile
import zipfile

RIDS = ("win-x64", "win-arm64", "osx-arm64", "linux-x64", "linux-arm64")


def verify_inventory(names, rid):
    if rid not in RIDS:
        raise ValueError(f"Unsupported RID: {rid}")
    windows = rid.startswith("win-")
    extension = ".dll" if windows else ".dylib" if rid.startswith("osx-") else ".so"
    prefix = "" if windows else "lib"
    required = {f"{prefix}{name}{extension}" for name in
                ("foundry_local", "onnxruntime", "onnxruntime-genai")}
    required.update(("foundry.exe", "foundrylocald.exe") if windows else ("foundry", "foundrylocald"))
    if not rid.startswith("osx-"):
        required.add(f"{prefix}onnxruntime_providers_shared{extension}")
    if windows:
        required.add("microsoft.windows.ai.machinelearning.dll")

    basenames = {PurePosixPath(name.replace("\\", "/")).name.lower() for name in names}
    missing = sorted(required - basenames)
    foreign = sorted(name for name in basenames
                     if (name.startswith(("onnxruntime", "libonnxruntime", "foundry_local", "libfoundry_local"))
                         and (name.endswith((".dll", ".so", ".dylib")) or ".so." in name)
                         and not name.endswith(extension))
                     or (not windows and name == "microsoft.windows.ai.machinelearning.dll"))
    if missing or foreign:
        raise ValueError(f"{rid} native inventory mismatch: missing={missing}, foreign={foreign}")


def inventory(path):
    path = Path(path)
    if path.is_dir():
        return [p.as_posix() for p in path.rglob("*") if p.is_file()]
    if path.name.endswith(".tar.gz"):
        with tarfile.open(path, "r:gz") as archive:
            return [m.name for m in archive.getmembers() if m.isfile() or m.issym() or m.islnk()]
    if path.suffix in (".msix", ".zip"):
        with zipfile.ZipFile(path) as archive:
            return [m.filename for m in archive.infolist() if not m.is_dir()]
    if path.suffix == ".pkg":
        with tempfile.TemporaryDirectory(prefix="foundry-inventory-") as temp:
            expanded = Path(temp) / "expanded"
            subprocess.run(["pkgutil", "--expand-full", str(path), str(expanded)], check=True)
            # Only inspect payloads, not installer scripts or metadata.
            return [name for payload in expanded.rglob("Payload") if payload.is_dir()
                    for name in inventory(payload)]
    raise ValueError(f"Unsupported package or missing publish directory: {path}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", choices=RIDS, required=True)
    parser.add_argument("--path", required=True, help="Merged publish directory or final .tar.gz/.msix/.zip/.pkg")
    args = parser.parse_args()
    try:
        verify_inventory(inventory(args.path), args.rid)
    except (ValueError, OSError, tarfile.TarError, zipfile.BadZipFile, subprocess.CalledProcessError) as error:
        parser.exit(1, f"ERROR: {error}\n")
    print(f"Native inventory verified: {args.rid}: {args.path}")


if __name__ == "__main__":
    main()
