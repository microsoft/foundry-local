#!/usr/bin/env python3
"""Package the Foundry CLI AOT binary as an MSIX for Windows."""

import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile


def find_makeappx() -> str | None:
    """Find makeappx.exe in Windows SDK paths."""
    sdk_root = os.path.join(
        os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"),
        "Windows Kits", "10", "bin",
    )
    if not os.path.isdir(sdk_root):
        return None
    # Search versioned dirs in descending order
    for ver_dir in sorted(os.listdir(sdk_root), reverse=True):
        candidate = os.path.join(sdk_root, ver_dir, "x64", "makeappx.exe")
        if os.path.isfile(candidate):
            return candidate
    return None


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Create an MSIX package for Foundry CLI (Windows)."
    )
    parser.add_argument(
        "--publish-dir", default=None,
        help="Path to the AOT publish directory containing foundry.exe plus all "
             "native runtime DLLs. Mutually exclusive with --binary-path.",
    )
    parser.add_argument(
        "--binary-path", default=None,
        help="(Legacy) Path to a standalone foundry.exe. Prefer --publish-dir so "
             "the MSIX includes the Foundry SDK, ONNX Runtime, and other native "
             "runtime DLLs the CLI needs.",
    )
    parser.add_argument(
        "--version", required=True,
        help="Product version (e.g. 0.12.1); normalized to x.y.z.w in the MSIX manifest.",
    )
    parser.add_argument(
        "--output-dir", required=True,
        help="Directory where the .msix will be written.",
    )
    parser.add_argument(
        "--rid", default="win-x64",
        choices=["win-x64", "win-arm64"],
        help="Runtime identifier (default: win-x64).",
    )
    parser.add_argument(
        "--makeappx", default=None,
        help="Path to makeappx.exe (auto-detected if omitted).",
    )
    args = parser.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.+_-]*", args.version):
        print("ERROR: Invalid package version: use only letters, digits, dots, hyphens, underscores, or plus signs.",
              file=sys.stderr)
        return 2

    if not args.publish_dir and not args.binary_path:
        print("ERROR: One of --publish-dir or --binary-path must be supplied.", file=sys.stderr)
        return 1
    if args.publish_dir and args.binary_path:
        print("ERROR: --publish-dir and --binary-path are mutually exclusive.", file=sys.stderr)
        return 1

    publish_dir = os.path.abspath(args.publish_dir) if args.publish_dir else None
    binary_path = os.path.abspath(args.binary_path) if args.binary_path else None
    output_dir = os.path.abspath(args.output_dir)
    script_dir = os.path.dirname(os.path.abspath(__file__))

    if publish_dir is not None:
        if not os.path.isdir(publish_dir):
            print(f"ERROR: Publish directory not found: {publish_dir}", file=sys.stderr)
            return 1
        binary_path = os.path.join(publish_dir, "foundry.exe")
        if not os.path.isfile(binary_path):
            print(f"ERROR: foundry.exe not found in publish dir: {publish_dir}", file=sys.stderr)
            return 1
        # Ship both binaries together. The daemon (foundrylocald.exe) MUST be
        # in the install payload alongside the CLI; without it `foundry server
        # start` fails with "foundrylocald not found".
        daemon_path = os.path.join(publish_dir, "foundrylocald.exe")
        if not os.path.isfile(daemon_path):
            print(f"ERROR: foundrylocald.exe not found in publish dir: {publish_dir}. "
                  f"The CI publish step must run dotnet publish on both Foundry.Cli "
                  f"AND Foundry.Daemon and merge the outputs.", file=sys.stderr)
            return 1
    else:
        if not os.path.isfile(binary_path):
            print(f"ERROR: Binary not found: {binary_path}", file=sys.stderr)
            return 1

    # MSIX uses the numeric version; the filename retains any SemVer suffix.
    numeric = re.split(r"[-+]", args.version, maxsplit=1)[0]
    if not re.fullmatch(r"[0-9]{1,5}(?:\.[0-9]{1,5}){0,3}", numeric) or any(
        int(part) > 65535 for part in numeric.split(".")
    ):
        print(f"ERROR: Version '{args.version}' must have one to four numeric parts between 0 and 65535 for MSIX.",
              file=sys.stderr)
        return 2
    parts = [int(part) for part in numeric.split(".")]
    version = ".".join(str(part) for part in parts + [0] * (4 - len(parts)))

    arch_map = {"win-x64": "x64", "win-arm64": "arm64"}
    arch = arch_map[args.rid]

    # Locate makeappx.exe
    makeappx = args.makeappx or find_makeappx()
    if not makeappx or not os.path.isfile(makeappx):
        print("ERROR: makeappx.exe not found. Install the Windows SDK or pass --makeappx.", file=sys.stderr)
        print("       Download: https://developer.microsoft.com/windows/downloads/windows-sdk/", file=sys.stderr)
        return 1

    os.makedirs(output_dir, exist_ok=True)

    msix_name = f"foundry-{args.version}-{args.rid}.msix"
    msix_path = os.path.join(output_dir, msix_name)

    print(f"Creating {msix_name} ...")
    print(f"  Source   : {publish_dir or binary_path}")
    print(f"  Arch     : {arch}")
    print(f"  Version  : {version}")
    print(f"  makeappx : {makeappx}")

    # Build a staging directory with the MSIX layout
    with tempfile.TemporaryDirectory(prefix="foundry-msix-") as staging:
        # Copy runtime payload. Prefer the full publish tree (foundry.exe,
        # private foundrylocald.exe, and all native runtime DLLs).
        if publish_dir is not None:
            for entry in os.listdir(publish_dir):
                src = os.path.join(publish_dir, entry)
                # Skip debug symbols and link-time import libs — neither is needed
                # at runtime and they'd inflate the MSIX significantly.
                lower = entry.lower()
                if lower.endswith(".pdb") or lower.endswith(".lib"):
                    continue
                # Don't clobber the manifest/assets we lay down below.
                if lower in ("appxmanifest.xml", "assets"):
                    continue
                dst = os.path.join(staging, entry)
                if os.path.isdir(src):
                    shutil.copytree(src, dst)
                else:
                    shutil.copy2(src, dst)
        else:
            shutil.copy2(binary_path, os.path.join(staging, "foundry.exe"))

        # Generate AppxManifest.xml from template
        template_path = os.path.join(script_dir, "AppxManifest.template.xml")
        if not os.path.isfile(template_path):
            print(f"ERROR: Manifest template not found: {template_path}", file=sys.stderr)
            return 1

        with open(template_path, "r", encoding="utf-8") as f:
            manifest = f.read()
        manifest = manifest.replace("{VERSION}", version)
        manifest = manifest.replace("{ARCH}", arch)
        with open(os.path.join(staging, "AppxManifest.xml"), "w", encoding="utf-8") as f:
            f.write(manifest)

        # Copy visual assets
        assets_src = os.path.join(script_dir, "assets")
        assets_dst = os.path.join(staging, "assets")
        if os.path.isdir(assets_src):
            shutil.copytree(assets_src, assets_dst)
        else:
            print("WARNING: No assets/ directory found — MSIX may lack visual assets.", file=sys.stderr)

        # Run makeappx pack
        cmd = [makeappx, "pack", "/d", staging, "/p", msix_path, "/o"]
        print(f"  Running : {' '.join(cmd)}")
        result = subprocess.run(cmd, capture_output=True, text=True)
        if result.returncode != 0:
            print(f"ERROR: makeappx failed (exit {result.returncode}):", file=sys.stderr)
            print(result.stdout, file=sys.stderr)
            print(result.stderr, file=sys.stderr)
            return 1

    size_mb = os.path.getsize(msix_path) / (1024 * 1024)
    print(f"  Size     : {size_mb:.2f} MB")
    print(f"  Output   : {msix_path}")
    print("Done.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
