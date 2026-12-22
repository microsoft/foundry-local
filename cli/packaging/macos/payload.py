#!/usr/bin/env python3
"""Prepare macOS runtime files and verify extracted release payloads."""

import argparse
import os
from pathlib import Path
import platform
import subprocess
import sys
import tempfile


def scratch_directory():
    directory = Path(__file__).resolve().parents[2] / "artifacts" / "macos-payload-checks"
    directory.mkdir(parents=True, exist_ok=True)
    return directory


def prepare_payload(root):
    root = Path(root)
    for name in ("foundry", "foundrylocald", "libonnxruntime.dylib"):
        if not (root / name).is_file():
            raise ValueError(f"Missing macOS payload file: {root / name}")
    alias = root / "libonnxruntime.1.dylib"
    if alias.exists() or alias.is_symlink():
        if not alias.is_symlink() or alias.readlink() != Path("libonnxruntime.dylib"):
            raise ValueError(f"Conflicting ONNX Runtime alias: {alias}")
    else:
        alias.symlink_to("libonnxruntime.dylib")
    for name in ("foundry", "foundrylocald"):
        (root / name).chmod(0o755)


def verify_payload(root, *, load):
    root = Path(root).resolve()
    alias = root / "libonnxruntime.1.dylib"
    if not alias.is_symlink() or os.readlink(alias) != "libonnxruntime.dylib":
        raise ValueError(f"Missing or invalid relative ONNX Runtime alias: {alias}")
    for name in ("foundry", "foundrylocald"):
        if not (root / name).is_file() or not os.access(root / name, os.X_OK):
            raise ValueError(f"Missing or non-executable macOS binary: {root / name}")
    for name in ("foundry", "foundrylocald", "libonnxruntime.dylib",
                 "libonnxruntime-genai.dylib", "libfoundry_local.dylib"):
        library = root / name
        if not library.is_file():
            raise ValueError(f"Missing macOS runtime library: {library}")
        output = subprocess.check_output(["otool", "-L", str(library)], text=True)
        for line in output.splitlines()[1:]:
            dependency = line.strip().split(" (", 1)[0]
            if dependency.startswith(("@rpath/", "@loader_path/", "@executable_path/")):
                relative = dependency.split("/", 1)[1]
                candidate = (root / relative).resolve()
                if root not in candidate.parents or not candidate.is_file():
                    raise ValueError(f"{name}: unresolved bundled dependency: {dependency}")
            elif dependency.startswith("/") and not dependency.startswith(("/usr/lib/", "/System/Library/")):
                raise ValueError(f"{name}: dependency outside packaged payload: {dependency}")
    if load:
        # Load only the packaged files, from a clean directory without build-tree DYLD overrides.
        environment = {key: value for key, value in os.environ.items() if not key.startswith("DYLD_")}
        with tempfile.TemporaryDirectory(prefix="native-load-", dir=scratch_directory()) as cwd:
            subprocess.run(
                [sys.executable, "-c",
                 "import ctypes, sys; handles = [ctypes.CDLL(p) for p in sys.argv[1:]]",
                 *(str(root / name) for name in
                   ("libonnxruntime.dylib", "libonnxruntime-genai.dylib", "libfoundry_local.dylib"))],
                cwd=cwd, env=environment, check=True, timeout=60,
            )


def verify_package(path):
    path = Path(path).resolve()
    with tempfile.TemporaryDirectory(prefix="verify-", dir=scratch_directory()) as temp:
        extracted = Path(temp) / "payload"
        if path.suffix == ".zip":
            extracted.mkdir()
            subprocess.run(["unzip", "-q", str(path), "-d", str(extracted)], check=True)
        elif path.suffix == ".pkg":
            subprocess.run(["pkgutil", "--expand-full", str(path), str(extracted)], check=True)
        else:
            raise ValueError(f"Unsupported macOS package: {path}")
        roots = [binary.parent for binary in extracted.rglob("foundrylocald")
                 if binary.is_file() and not any(part.endswith(".dSYM") for part in binary.parts)]
        if len(roots) != 1:
            raise ValueError(f"Expected one daemon payload in {path}, found {len(roots)}")
        native = platform.machine().lower() in ("arm64", "aarch64")
        verify_payload(roots[0], load=native)
        if not native:
            print("WARNING: native load check requires Apple Silicon; dependency checks passed on this host.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    action = parser.add_mutually_exclusive_group(required=True)
    action.add_argument("--prepare-dir")
    action.add_argument("--verify-package")
    args = parser.parse_args()
    try:
        if args.prepare_dir:
            prepare_payload(args.prepare_dir)
        else:
            if sys.platform != "darwin":
                raise ValueError("Final macOS package verification requires macOS.")
            verify_package(args.verify_package)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(1, f"ERROR: {error}\n")
    print("macOS payload verified.")


if __name__ == "__main__":
    main()
