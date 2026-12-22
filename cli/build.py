#!/usr/bin/env python3
"""Cross-platform build entry point for the Foundry Local CLI.

Publishes the CLI and the daemon for a given runtime identifier (RID),
merges the daemon's publish output into the CLI's so the result is a
single self-contained folder you can run, and (optionally) hands that
folder to the platform-specific packager.

Examples:
    # Publish for the host RID into artifacts/dist/<rid>
    python build.py

    # Cross-publish for Linux x64
    python build.py --rid linux-x64

    # Publish + run unit tests + build a platform package
    python build.py --test --package

    # Override version + output location
    python build.py --version 1.2.3 --output-dir artifacts/custom
"""

from __future__ import annotations

import argparse
import os
import platform
import re
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Iterable
from xml.etree import ElementTree

REPO_ROOT = Path(__file__).resolve().parent
SOLUTION = REPO_ROOT / "foundry-local-cli.sln"
CLI_PROJECT = REPO_ROOT / "src" / "Foundry.Cli" / "Foundry.Cli.csproj"
DAEMON_PROJECT = REPO_ROOT / "src" / "Foundry.Daemon" / "Foundry.Daemon.csproj"
DIRECTORY_BUILD_PROPS = REPO_ROOT / "Directory.Build.props"

SUPPORTED_RIDS = ("win-x64", "win-arm64", "osx-arm64", "linux-x64", "linux-arm64")

# Packaged formats are only produced for the RIDs CI ships today.
PACKAGER_SCRIPTS = {
    "win-x64":     REPO_ROOT / "packaging" / "windows" / "package.py",
    "win-arm64":   REPO_ROOT / "packaging" / "windows" / "package.py",
    "osx-arm64":   REPO_ROOT / "packaging" / "macos"   / "package.py",
    "linux-x64":   REPO_ROOT / "packaging" / "linux"   / "package.py",
    "linux-arm64": REPO_ROOT / "packaging" / "linux"   / "package.py",
}

MERGE_GUARD_SCRIPT = REPO_ROOT / "packaging" / "publish_merge_guard.py"


def detect_host_rid() -> str:
    system = platform.system().lower()
    machine = platform.machine().lower()
    arch = {
        "amd64": "x64", "x86_64": "x64",
        "arm64": "arm64", "aarch64": "arm64",
    }.get(machine, machine)
    if system == "windows":
        return f"win-{arch}"
    if system == "darwin":
        return f"osx-{arch}"
    if system == "linux":
        return f"linux-{arch}"
    raise RuntimeError(f"Unsupported host platform: {system}/{machine}")


def read_version_from_props() -> str:
    try:
        props = ElementTree.parse(DIRECTORY_BUILD_PROPS)
    except (OSError, ElementTree.ParseError) as exc:
        raise ValueError(f"Cannot read the CLI version from {DIRECTORY_BUILD_PROPS}: {exc}") from exc
    versions = props.findall("./PropertyGroup/Version")
    if len(versions) != 1 or not (version := (versions[0].text or "").strip()):
        raise ValueError(f"Expected one non-empty <Version> in {DIRECTORY_BUILD_PROPS}.")
    return version


def section(title: str) -> None:
    bar = "=" * max(8, len(title) + 4)
    print(f"\n{bar}\n  {title}\n{bar}", flush=True)


def run(cmd: list[str], *, cwd: Path | None = None) -> None:
    printable = " ".join(_shell_quote(a) for a in cmd)
    print(f"$ {printable}", flush=True)
    result = subprocess.run(cmd, cwd=str(cwd) if cwd else None)
    if result.returncode != 0:
        raise SystemExit(result.returncode)


def _shell_quote(arg: str) -> str:
    if not arg or any(c.isspace() for c in arg) or any(c in arg for c in '"\''):
        return '"' + arg.replace('"', '\\"') + '"'
    return arg


def publish_dir_for(rid: str, configuration: str, project_name: str) -> Path:
    # Matches the layout produced by Directory.Build.props (ArtifactsPath = artifacts/).
    return REPO_ROOT / "artifacts" / "publish" / project_name / f"{configuration.lower()}_{rid}"


def dotnet_publish(project: Path, *, rid: str, configuration: str, extra: Iterable[str]) -> Path:
    # Native AOT (PublishAot=true) controls the publish shape; build.py relies
    # on the project properties instead of offering a separate publish-mode
    # switch.
    cmd = [
        "dotnet", "publish", str(project),
        "-c", configuration,
        "-r", rid,
        f"-p:RuntimeIdentifier={rid}",
    ]
    # Keep cross-publishes for non-Windows targets explicitly on plain net10.0,
    # matching the CI matrix and avoiding any Windows-specific TFM override
    # supplied through extra MSBuild properties.
    if not rid.startswith("win"):
        cmd.append("-p:TargetFramework=net10.0")
    cmd.extend(extra)
    run(cmd)
    out = publish_dir_for(rid, configuration, project.stem)
    if not out.is_dir():
        raise SystemExit(f"ERROR: expected publish dir not found: {out}")
    return out


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(
        prog="build.py",
        description="Build, publish, merge, and (optionally) package the Foundry CLI.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog=__doc__,
    )
    p.add_argument("--rid", default=None, choices=SUPPORTED_RIDS,
                   help="Target runtime identifier (default: host RID).")
    p.add_argument("--configuration", "-c", default="Release",
                   help="MSBuild configuration (default: Release).")
    p.add_argument("--output-dir", default=None,
                   help="Directory for the merged publish tree (default: artifacts/dist/<rid>).")
    p.add_argument("--clean", action="store_true",
                   help="Delete prior publish + merged output before building.")
    p.add_argument("--test", action="store_true",
                   help="Run the unit test suite (Category=Unit) before publishing.")
    p.add_argument("--package", action="store_true",
                   help="After publishing, build the platform package (.msix/.pkg/.tar.gz).")
    p.add_argument("--version", default=None,
                   help="Build and package version (default: from Directory.Build.props).")
    p.add_argument("--package-output-dir", default=None,
                   help="Directory for built packages (default: artifacts/packages).")
    p.add_argument("--projects", nargs="+", choices=("cli", "daemon"), default=["cli", "daemon"],
                   help="Subset of projects to publish (default: both).")
    p.add_argument("--extra", nargs=argparse.REMAINDER, default=[],
                   help="Extra arguments passed verbatim to `dotnet publish` (use after `--`).")
    return p.parse_args()


def main() -> int:
    args = parse_args()
    rid = args.rid or detect_host_rid()
    if rid not in SUPPORTED_RIDS:
        print(
            f"ERROR: RID '{rid}' is not shipped by this release. "
            f"Supported: {', '.join(SUPPORTED_RIDS)}.",
            file=sys.stderr,
        )
        return 2
    configuration = args.configuration
    try:
        version = args.version if args.version is not None else read_version_from_props()
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.+_-]*", version):
        print("ERROR: Invalid version: use only letters, digits, dots, hyphens, underscores, or plus signs.",
              file=sys.stderr)
        return 2

    output_dir = Path(args.output_dir).resolve() if args.output_dir else (
        REPO_ROOT / "artifacts" / "dist" / rid
    )
    package_output_dir = Path(args.package_output_dir).resolve() if args.package_output_dir else (REPO_ROOT / "artifacts" / "packages")

    extra = list(args.extra or [])
    # `nargs=REMAINDER` keeps a leading "--" — strip it so it doesn't reach dotnet.
    if extra and extra[0] == "--":
        extra = extra[1:]
    version_property = f"-p:Version={version}"
    section("Configuration")
    print(f"  Repo root      : {REPO_ROOT}")
    print(f"  RID            : {rid}")
    print(f"  Configuration  : {configuration}")
    print(f"  Projects       : {', '.join(args.projects)}")
    print(f"  Output dir     : {output_dir}")
    print(f"  Version        : {version}")
    if args.package:
        print(f"  Package        : yes -> {package_output_dir}")
    if extra:
        print(f"  Extra publish  : {' '.join(extra)}")

    if args.clean:
        section("Clean")
        for project in (CLI_PROJECT, DAEMON_PROJECT):
            stale = publish_dir_for(rid, configuration, project.stem)
            if stale.exists():
                print(f"  rm -rf {stale}")
                shutil.rmtree(stale)
        if output_dir.exists():
            print(f"  rm -rf {output_dir}")
            shutil.rmtree(output_dir)

    if args.test:
        section("Test (Category=Unit)")
        run(["dotnet", "test", str(SOLUTION), "-c", configuration,
             "--filter", "Category=Unit", "--nologo", version_property])

    output_dir.mkdir(parents=True, exist_ok=True)

    cli_publish: Path | None = None
    daemon_publish: Path | None = None

    if "cli" in args.projects:
        section(f"Publish Foundry.Cli ({rid})")
        cli_publish = dotnet_publish(CLI_PROJECT, rid=rid, configuration=configuration,
                                     extra=[*extra, version_property])
    if "daemon" in args.projects:
        section(f"Publish Foundry.Daemon ({rid})")
        daemon_publish = dotnet_publish(DAEMON_PROJECT, rid=rid, configuration=configuration,
                                        extra=[*extra, version_property])

    section("Merge + validate publish output")
    merge_cmd = [
        sys.executable,
        str(MERGE_GUARD_SCRIPT),
        "--destination-dir", str(output_dir),
        "--rid", rid,
        "--trim-symbols",
        "--evidence-out", str(output_dir.with_name(f"{output_dir.name}-publish-merge-evidence.json")),
    ]
    if cli_publish:
        merge_cmd.extend([
            "--source", f"cli={cli_publish}",
        ])
    if daemon_publish:
        merge_cmd.extend([
            "--source", f"daemon={daemon_publish}",
        ])
    if cli_publish and daemon_publish:
        merge_cmd.extend(["--require-cli-binary", "--require-daemon-binary"])

    run(merge_cmd)

    merged_count = 0
    for _root, _dirs, files in os.walk(output_dir):
        merged_count += len(files)
    print(f"  Result   : {output_dir} ({merged_count} files)")

    inventory_check = [sys.executable, str(REPO_ROOT / "packaging" / "verify_inventory.py"), "--rid", rid, "--path"]
    if cli_publish is not None and daemon_publish is not None:
        if rid == "osx-arm64" and platform.system().lower() == "darwin":
            run([sys.executable, str(REPO_ROOT / "packaging" / "macos" / "payload.py"),
                 "--prepare-dir", str(output_dir)])
        run([*inventory_check, str(output_dir)])

    if args.package:
        section(f"Package ({rid})")
        packager = PACKAGER_SCRIPTS.get(rid)
        if packager is None:
            print(f"ERROR: no packager defined for RID '{rid}'. "
                  f"Supported: {', '.join(PACKAGER_SCRIPTS)}.", file=sys.stderr)
            return 2
        # macOS packager refuses to run off-host because it shells out to pkgbuild.
        if rid.startswith("osx") and platform.system().lower() != "darwin":
            print("ERROR: macOS .pkg packaging requires running on macOS.", file=sys.stderr)
            return 2
        if rid.startswith("win") and platform.system().lower() != "windows":
            print("ERROR: Windows MSIX packaging requires running on Windows (needs makeappx.exe).",
                  file=sys.stderr)
            return 2
        package_output_dir.mkdir(parents=True, exist_ok=True)

        cmd = [sys.executable, str(packager),
               "--publish-dir", str(output_dir),
               "--version", version,
               "--output-dir", str(package_output_dir)]
        if rid.startswith("win"):
            cmd.extend(["--rid", rid])
        elif rid.startswith("linux"):
            cmd.extend(["--rid", rid])
        run(cmd)
        extension = "msix" if rid.startswith("win") else "pkg" if rid.startswith("osx") else "tar.gz"
        run([*inventory_check, str(package_output_dir / f"foundry-{version}-{rid}.{extension}")])
        if rid == "osx-arm64":
            run([sys.executable, str(REPO_ROOT / "packaging" / "macos" / "payload.py"),
                 "--verify-package", str(package_output_dir / f"foundry-{version}-{rid}.{extension}")])

    section("Done")
    print(f"  Publish tree : {output_dir}")
    if args.package:
        print(f"  Packages     : {package_output_dir}")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)
