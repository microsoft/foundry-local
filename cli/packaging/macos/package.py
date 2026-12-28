#!/usr/bin/env python3
"""Package the Foundry CLI AOT publish tree as a .pkg installer for macOS."""

import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile

if __package__:
    from .payload import prepare_payload
else:
    from payload import prepare_payload

LIB_INSTALL_PATH = "/usr/local/lib/foundry-cli"
BIN_INSTALL_PATH = "/usr/local/bin/foundry"


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Create a .pkg installer for Foundry CLI (macOS)."
    )
    parser.add_argument(
        "--publish-dir", default=None,
        help="Path to the AOT publish directory containing foundry plus all native "
             "runtime dylibs. Mutually exclusive with --binary-path.",
    )
    parser.add_argument(
        "--binary-path", default=None,
        help="(Legacy) Path to a standalone foundry binary. Prefer --publish-dir.",
    )
    parser.add_argument(
        "--version", required=True,
        help="Version string (e.g. 0.12.1).",
    )
    parser.add_argument(
        "--output-dir", required=True,
        help="Directory where the .pkg will be written.",
    )
    parser.add_argument(
        "--identifier", default="com.microsoft.foundry-cli",
        help="Package identifier (default: com.microsoft.foundry-cli).",
    )
    parser.add_argument(
        "--sign-identity", default=None,
        help="Developer ID Installer identity for signing (optional).",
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

    # Verify we're on macOS (pkgbuild/productbuild are macOS-only)
    if sys.platform != "darwin":
        print("ERROR: .pkg packaging requires macOS (pkgbuild/productbuild).", file=sys.stderr)
        return 1

    os.makedirs(output_dir, exist_ok=True)

    pkg_name = f"foundry-{args.version}-osx-arm64.pkg"
    pkg_path = os.path.join(output_dir, pkg_name)

    print(f"Creating {pkg_name} ...")
    print(f"  Source     : {publish_dir or binary_path}")
    print(f"  Identifier : {args.identifier}")
    print(f"  Version    : {args.version}")

    with tempfile.TemporaryDirectory(prefix="foundry-pkg-") as staging:
        # Install layout:
        #   /usr/local/lib/foundry-cli/  ← entire publish tree (foundry + dylibs)
        #   /usr/local/bin/foundry       ← symlink to the binary above
        # so the runtime loader finds the SDK / ONNX dylibs in the same dir as
        # the executable.
        install_root = os.path.join(staging, "root")
        lib_dir = os.path.join(install_root, LIB_INSTALL_PATH.lstrip("/"))
        bin_dir = os.path.join(install_root, os.path.dirname(BIN_INSTALL_PATH).lstrip("/"))
        os.makedirs(lib_dir)
        os.makedirs(bin_dir)

        if publish_dir is not None:
            for entry in os.listdir(publish_dir):
                lower = entry.lower()
                if lower.endswith(".pdb") or lower.endswith(".lib"):
                    continue
                src = os.path.join(publish_dir, entry)
                dst = os.path.join(lib_dir, entry)
                if os.path.isdir(src):
                    shutil.copytree(src, dst, symlinks=True)
                else:
                    shutil.copy2(src, dst, follow_symlinks=False)
        else:
            shutil.copy2(binary_path, os.path.join(lib_dir, "foundry"))

        os.chmod(os.path.join(lib_dir, "foundry"), 0o755)
        # The daemon binary must also be executable. The publish output
        # may have lost the +x bit during cross-platform build/copy.
        daemon_in_lib = os.path.join(lib_dir, "foundrylocald")
        if os.path.isfile(daemon_in_lib):
            os.chmod(daemon_in_lib, 0o755)

        if publish_dir is not None:
            prepare_payload(lib_dir)

        # Symlink /usr/local/bin/foundry → /usr/local/lib/foundry-cli/foundry.
        os.symlink(
            os.path.join(LIB_INSTALL_PATH, "foundry"),
            os.path.join(bin_dir, os.path.basename(BIN_INSTALL_PATH)),
        )

        # Step 1: pkgbuild — create component package
        component_pkg = os.path.join(staging, "foundry-component.pkg")
        pkgbuild_cmd = [
            "pkgbuild",
            "--root", install_root,
            "--identifier", args.identifier,
            "--version", args.version,
            "--install-location", "/",
            component_pkg,
        ]
        if args.sign_identity:
            pkgbuild_cmd.extend(["--sign", args.sign_identity])

        print(f"  Running : pkgbuild ...")
        result = subprocess.run(pkgbuild_cmd, capture_output=True, text=True)
        if result.returncode != 0:
            print(f"ERROR: pkgbuild failed (exit {result.returncode}):", file=sys.stderr)
            print(result.stdout, file=sys.stderr)
            print(result.stderr, file=sys.stderr)
            return 1

        # Step 2: productbuild — create distribution package
        productbuild_cmd = [
            "productbuild",
            "--package", component_pkg,
            pkg_path,
        ]
        if args.sign_identity:
            productbuild_cmd.extend(["--sign", args.sign_identity])

        print(f"  Running : productbuild ...")
        result = subprocess.run(productbuild_cmd, capture_output=True, text=True)
        if result.returncode != 0:
            print(f"ERROR: productbuild failed (exit {result.returncode}):", file=sys.stderr)
            print(result.stdout, file=sys.stderr)
            print(result.stderr, file=sys.stderr)
            return 1

    size_mb = os.path.getsize(pkg_path) / (1024 * 1024)
    print(f"  Size     : {size_mb:.2f} MB")
    print(f"  Output   : {pkg_path}")
    print()
    print("  To sign for distribution:")
    print('    productsign --sign "Developer ID Installer: ..." foundry.pkg foundry-signed.pkg')
    print("  To notarize:")
    print("    xcrun notarytool submit foundry-signed.pkg --apple-id ... --team-id ... --wait")
    print()
    print("Done.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
