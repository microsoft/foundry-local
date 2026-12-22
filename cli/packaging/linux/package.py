#!/usr/bin/env python3
"""Package the Foundry CLI AOT publish tree into a tarball for Linux."""

import argparse
import io
import os
import re
import stat
import sys
import tarfile

INSTALL_SCRIPT = """\
#!/bin/bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
LIB_DIR="/usr/local/lib/foundry-cli"
BIN_LINK="/usr/local/bin/foundry"

# Use sudo only when we're not already root and sudo is available. Minimal
# container/root environments often lack sudo entirely; bare-metal user
# installs on Ubuntu/Fedora/etc. need it.
if [ "$(id -u)" -eq 0 ]; then
    SUDO=""
elif command -v sudo >/dev/null 2>&1; then
    SUDO="sudo"
else
    echo "ERROR: this script needs root to write to ${LIB_DIR} and ${BIN_LINK}." >&2
    echo "       Re-run as root, or install 'sudo' first." >&2
    exit 1
fi

echo "Installing foundry-cli to ${LIB_DIR} ..."

# Wipe any previous install so renamed/removed native deps don't linger and get
# loaded by mistake on next run.
${SUDO} rm -rf "${LIB_DIR}"
${SUDO} mkdir -p "${LIB_DIR}"
${SUDO} mkdir -p "$(dirname "${BIN_LINK}")"

${SUDO} cp -R "${SCRIPT_DIR}/lib/." "${LIB_DIR}/"
${SUDO} chmod +x "${LIB_DIR}/foundry"
# The daemon binary must be executable too. The CLI spawns it via Process.Start.
if [ -f "${LIB_DIR}/foundrylocald" ]; then
    ${SUDO} chmod +x "${LIB_DIR}/foundrylocald"
fi
${SUDO} ln -sf "${LIB_DIR}/foundry" "${BIN_LINK}"
echo "Done. Run 'foundry --help' to get started."
"""


def _add_path(tf: tarfile.TarFile, src: str, arc_prefix: str) -> None:
    """Recursively add files from src into the tarball under arc_prefix.
    Skips PDBs and import libs (not needed at runtime)."""
    for root, _dirs, files in os.walk(src):
        rel = os.path.relpath(root, src)
        for name in files:
            lower = name.lower()
            if lower.endswith(".pdb") or lower.endswith(".lib"):
                continue
            full = os.path.join(root, name)
            arc = os.path.join(arc_prefix, rel, name) if rel != "." else os.path.join(arc_prefix, name)
            tf.add(full, arcname=arc)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Create a tarball package for Foundry CLI (Linux)."
    )
    parser.add_argument(
        "--publish-dir", default=None,
        help="Path to the AOT publish directory containing foundry plus all native "
             "runtime .so files. Mutually exclusive with --binary-path.",
    )
    parser.add_argument(
        "--binary-path", default=None,
        help="(Legacy) Path to a standalone foundry binary. Prefer --publish-dir.",
    )
    parser.add_argument(
        "--version",
        required=True,
        help="Version string (e.g. 0.12.1).",
    )
    parser.add_argument(
        "--output-dir",
        required=True,
        help="Directory where the tarball will be written.",
    )
    parser.add_argument(
        "--rid", default="linux-x64",
        choices=["linux-x64", "linux-arm64"],
        help="Runtime identifier (default: linux-x64). Used to name the tarball.",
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

    if publish_dir is not None:
        if not os.path.isdir(publish_dir):
            print(f"ERROR: Publish directory not found: {publish_dir}", file=sys.stderr)
            return 1
        if not os.path.isfile(os.path.join(publish_dir, "foundry")):
            print(f"ERROR: foundry binary not found in publish dir: {publish_dir}", file=sys.stderr)
            return 1
        # Ship both binaries together. The daemon (foundrylocald) MUST be in
        # the install payload; without it `foundry server start` fails with
        # "foundrylocald not found".
        if not os.path.isfile(os.path.join(publish_dir, "foundrylocald")):
            print(f"ERROR: foundrylocald binary not found in publish dir: {publish_dir}. "
                  f"The CI publish step must run dotnet publish on both Foundry.Cli "
                  f"AND Foundry.Daemon and merge the outputs.", file=sys.stderr)
            return 1
    elif not os.path.isfile(binary_path):
        print(f"ERROR: Binary not found: {binary_path}", file=sys.stderr)
        return 1

    os.makedirs(output_dir, exist_ok=True)

    tar_name = f"foundry-{args.version}-{args.rid}.tar.gz"
    tar_path = os.path.join(output_dir, tar_name)
    prefix = f"foundry-{args.version}-{args.rid}"

    print(f"Creating {tar_name} ...")
    print(f"  Source : {publish_dir or binary_path}")
    print(f"  Output : {tar_path}")

    with tarfile.open(tar_path, "w:gz") as tf:
        if publish_dir is not None:
            # Lay everything (foundry + native deps) under lib/ — install.sh moves
            # it to /usr/local/lib/foundry-cli and symlinks /usr/local/bin/foundry.
            _add_path(tf, publish_dir, f"{prefix}/lib")
        else:
            tf.add(binary_path, arcname=f"{prefix}/lib/foundry")

        # install.sh from memory
        script_bytes = INSTALL_SCRIPT.encode("utf-8")
        info = tarfile.TarInfo(name=f"{prefix}/install.sh")
        info.size = len(script_bytes)
        info.mode = stat.S_IRWXU | stat.S_IRGRP | stat.S_IXGRP | stat.S_IROTH | stat.S_IXOTH  # 0o755
        tf.addfile(info, io.BytesIO(script_bytes))

    size_mb = os.path.getsize(tar_path) / (1024 * 1024)
    print(f"  Size   : {size_mb:.2f} MB")
    print("Done.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
