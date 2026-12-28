#!/usr/bin/env python3
"""Merge publish trees, rejecting conflicting destination files."""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import sys
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path

_TRIM_EXTENSIONS = {".pdb", ".lib"}


class ValidationError(Exception):
    """Raised when publish files cannot be merged safely."""


@dataclass(frozen=True)
class PublishFile:
    source_label: str
    absolute_path: Path
    relative_path: str
    sha256: str


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while chunk := stream.read(1024 * 1024):
            digest.update(chunk)
    return digest.hexdigest()


def _parse_sources(values: list[str]) -> dict[str, Path]:
    sources: dict[str, Path] = {}
    for raw in values:
        label, separator, path = raw.partition("=")
        label, path = label.strip(), path.strip()
        if not separator or not label or not path:
            raise ValidationError(f"--source value '{raw}' must be in the format label=path.")
        if label in sources:
            raise ValidationError(f"--source label '{label}' is specified more than once.")
        sources[label] = Path(path).expanduser().resolve()
    if not sources:
        raise ValidationError("At least one --source label=path entry is required.")
    return sources


def _collect_publish_files(label: str, root: Path, *, trim_symbols: bool) -> list[PublishFile]:
    if not root.is_dir():
        raise ValidationError(f"Publish source '{label}' does not exist: {root}")
    files = []
    for path in sorted(root.rglob("*")):
        if not path.is_file() or (trim_symbols and path.suffix.lower() in _TRIM_EXTENSIONS):
            continue
        files.append(PublishFile(label, path, path.relative_to(root).as_posix(), _sha256(path)))
    return files


def _destination_key(relative_path: str, rid: str) -> str:
    # Windows and typical macOS installations use case-insensitive filesystems.
    return relative_path.casefold() if sys.platform in ("win32", "darwin") or rid.startswith(("win-", "osx-")) else relative_path


def _build_merge_plan(
    files_by_source: dict[str, list[PublishFile]], rid: str,
) -> tuple[dict[str, PublishFile], list[dict[str, str]]]:
    winners: dict[str, PublishFile] = {}
    duplicates: list[dict[str, str]] = []
    for label in sorted(files_by_source):
        for file in files_by_source[label]:
            key = _destination_key(file.relative_path, rid)
            existing = winners.get(key)
            if existing is None:
                winners[key] = file
            elif existing.sha256 != file.sha256:
                raise ValidationError(
                    f"Destination collision with different hashes for '{file.relative_path}': "
                    f"{existing.source_label}:{existing.absolute_path} ({existing.sha256}) vs "
                    f"{file.source_label}:{file.absolute_path} ({file.sha256})"
                )
            else:
                duplicates.append({
                    "relativePath": existing.relative_path,
                    "hash": file.sha256,
                    "keptFrom": f"{existing.source_label}:{existing.absolute_path}",
                    "skippedFrom": f"{file.source_label}:{file.absolute_path}",
                })

    for key, file in winners.items():
        for parent in Path(key).parents:
            if parent.as_posix() in winners:
                raise ValidationError(f"File/directory destination collision for '{file.relative_path}'.")
    return winners, duplicates


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", action="append", default=[], metavar="label=path",
                        help="Publish tree to merge. Repeatable.")
    parser.add_argument("--destination-dir", required=True, help="Merged output directory (replaced on success).")
    parser.add_argument("--rid", required=True, help="Target runtime identifier.")
    parser.add_argument("--trim-symbols", action="store_true", help="Exclude .pdb and .lib files.")
    parser.add_argument("--require-cli-binary", action="store_true")
    parser.add_argument("--require-daemon-binary", action="store_true")
    parser.add_argument("--evidence-out", help="Optional JSON path for merge and deduplication evidence.")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    try:
        sources = _parse_sources(args.source)
        destination = Path(args.destination_dir).expanduser().resolve()
        for source in sources.values():
            if destination.is_relative_to(source) or source.is_relative_to(destination):
                raise ValidationError(f"Destination '{destination}' must not overlap source '{source}'.")

        files_by_source = {
            label: _collect_publish_files(label, root, trim_symbols=args.trim_symbols)
            for label, root in sorted(sources.items())
        }
        winners, duplicates = _build_merge_plan(files_by_source, args.rid)
        suffix = ".exe" if args.rid.startswith("win-") else ""
        for required, name in (
            (args.require_cli_binary, f"foundry{suffix}"),
            (args.require_daemon_binary, f"foundrylocald{suffix}"),
        ):
            if required and _destination_key(name, args.rid) not in winners:
                raise ValidationError(f"Missing required binary '{name}' in merged publish sources.")

        if destination.exists():
            shutil.rmtree(destination)
        destination.mkdir(parents=True)
        for file in winners.values():
            target = destination / file.relative_path
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(file.absolute_path, target)

        if args.evidence_out:
            evidence = {
                "rid": args.rid,
                "generatedAtUtc": datetime.now(timezone.utc).isoformat(),
                "sources": [
                    {"label": label, "path": str(root), "fileCount": len(files_by_source[label])}
                    for label, root in sorted(sources.items())
                ],
                "deduplicatedDestinationEntries": duplicates,
                "mergedFileCount": len(winners),
            }
            evidence_path = Path(args.evidence_out)
            evidence_path.parent.mkdir(parents=True, exist_ok=True)
            evidence_path.write_text(json.dumps(evidence, indent=2), encoding="utf-8")

        print(f"Merged output: {destination} ({len(winners)} files)")
        print(f"Deduplicated destination entries: {len(duplicates)}")
        return 0
    except (ValidationError, OSError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
