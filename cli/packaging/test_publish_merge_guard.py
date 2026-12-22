import contextlib
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

import publish_merge_guard as guard


class PublishMergeTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.cli = self.root / "cli"
        self.daemon = self.root / "daemon"
        self.destination = self.root / "merged"
        self.evidence = self.root / "evidence.json"
        self.write(self.cli, "foundry.exe", b"cli")
        self.write(self.daemon, "foundrylocald.exe", b"daemon")

    def write(self, root, name, content):
        path = root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)
        return path

    def run_merge(self, *, cli=None, destination=None, rid="win-x64"):
        args = [
            "publish_merge_guard.py",
            "--source", f"cli={cli or self.cli}",
            "--source", f"daemon={self.daemon}",
            "--destination-dir", str(destination or self.destination),
            "--rid", rid, "--trim-symbols",
            "--require-cli-binary", "--require-daemon-binary",
            "--evidence-out", str(self.evidence),
        ]
        stderr = io.StringIO()
        with patch("sys.argv", args), contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(stderr):
            result = guard.main()
        return result, stderr.getvalue()

    def test_merges_without_restore_graphs_and_trims_symbols(self):
        self.write(self.cli, "debug.pdb", b"debug")
        self.write(self.daemon, "nested/import.lib", b"import")
        self.write(self.daemon, "notices/runtime.txt", b"notice")
        result, error = self.run_merge()
        self.assertEqual(result, 0, error)
        self.assertEqual((self.destination / "foundry.exe").read_bytes(), b"cli")
        self.assertEqual((self.destination / "notices/runtime.txt").read_bytes(), b"notice")
        self.assertFalse((self.destination / "debug.pdb").exists())
        self.assertFalse((self.destination / "nested/import.lib").exists())

    def test_conflicting_destination_fails_without_replacing_existing_output(self):
        self.write(self.cli, "onnxruntime.dll", b"first")
        self.write(self.daemon, "onnxruntime.dll", b"second")
        existing = self.write(self.destination, "existing.txt", b"keep")
        result, error = self.run_merge()
        self.assertNotEqual(result, 0)
        self.assertIn("Destination collision", error)
        self.assertEqual(existing.read_bytes(), b"keep")

    def test_identical_files_are_deduplicated_with_evidence(self):
        self.write(self.cli, "onnxruntime.dll", b"shared")
        self.write(self.daemon, "onnxruntime.dll", b"shared")
        result, error = self.run_merge()
        self.assertEqual(result, 0, error)
        evidence = json.loads(self.evidence.read_text(encoding="utf-8"))
        self.assertEqual(evidence["mergedFileCount"], 3)
        self.assertEqual(len(evidence["deduplicatedDestinationEntries"]), 1)
        self.assertEqual(evidence["deduplicatedDestinationEntries"][0]["relativePath"], "onnxruntime.dll")

    def test_same_basename_in_separate_directories_is_allowed(self):
        self.write(self.cli, "first/runtime.dll", b"first")
        self.write(self.daemon, "second/runtime.dll", b"second")
        result, error = self.run_merge()
        self.assertEqual(result, 0, error)
        self.assertEqual((self.destination / "first/runtime.dll").read_bytes(), b"first")
        self.assertEqual((self.destination / "second/runtime.dll").read_bytes(), b"second")

    def test_case_only_collisions_fail_on_case_insensitive_targets(self):
        for rid in ("win-x64", "osx-arm64"):
            with self.subTest(rid=rid):
                self.write(self.cli, "Runtime.dll", b"first")
                self.write(self.daemon, "runtime.dll", b"second")
                result, error = self.run_merge(rid=rid)
                self.assertNotEqual(result, 0)
                self.assertIn("Destination collision", error)

    def test_linux_case_distinct_paths_respect_host_filesystem(self):
        self.write(self.cli, "foundry", b"cli")
        self.write(self.daemon, "foundrylocald", b"daemon")
        self.write(self.cli, "Runtime.so", b"first")
        self.write(self.daemon, "runtime.so", b"second")
        result, error = self.run_merge(rid="linux-x64")
        if sys.platform in ("win32", "darwin"):
            self.assertNotEqual(result, 0)
            self.assertIn("Destination collision", error)
            return
        self.assertEqual(result, 0, error)
        self.assertEqual((self.destination / "Runtime.so").read_bytes(), b"first")
        self.assertEqual((self.destination / "runtime.so").read_bytes(), b"second")
        evidence = json.loads(self.evidence.read_text(encoding="utf-8"))
        self.assertEqual(evidence["mergedFileCount"], 6)

    def test_file_directory_conflict_fails_before_copying(self):
        self.write(self.cli, "payload", b"file")
        self.write(self.daemon, "payload/native.dll", b"nested")
        result, error = self.run_merge()
        self.assertNotEqual(result, 0)
        self.assertIn("collision", error.lower())
        self.assertFalse(self.destination.exists())

    def test_source_nested_inside_destination_is_preserved(self):
        nested = self.destination / "source"
        source = self.write(nested, "foundry.exe", b"keep")
        result, error = self.run_merge(cli=nested)
        self.assertNotEqual(result, 0)
        self.assertIn("overlap", error)
        self.assertEqual(source.read_bytes(), b"keep")

    def test_destination_nested_inside_source_is_rejected(self):
        result, error = self.run_merge(destination=self.cli / "merged")
        self.assertNotEqual(result, 0)
        self.assertIn("overlap", error)
        self.assertTrue((self.cli / "foundry.exe").exists())

    def test_missing_binary_does_not_replace_existing_output(self):
        (self.daemon / "foundrylocald.exe").unlink()
        existing = self.write(self.destination, "existing.txt", b"keep")
        result, error = self.run_merge()
        self.assertNotEqual(result, 0)
        self.assertIn("Missing required binary", error)
        self.assertEqual(existing.read_bytes(), b"keep")

    def test_successful_merge_removes_stale_destination_files(self):
        stale = self.write(self.destination, "stale.dll", b"stale")
        result, error = self.run_merge()
        self.assertEqual(result, 0, error)
        self.assertFalse(stale.exists())

    def test_missing_source_is_an_explicit_error(self):
        result, error = self.run_merge(cli=self.root / "missing")
        self.assertNotEqual(result, 0)
        self.assertIn("does not exist", error)


if __name__ == "__main__":
    unittest.main()
