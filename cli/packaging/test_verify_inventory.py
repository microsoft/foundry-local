import argparse
import io
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import build
from verify_inventory import inventory, verify_inventory
from windows import package as windows_package


class InventoryTests(unittest.TestCase):
    PAYLOADS = {
        "win-x64": ["foundry.exe", "foundrylocald.exe", "foundry_local.dll", "onnxruntime.dll",
                    "onnxruntime-genai.dll", "onnxruntime_providers_shared.dll",
                    "Microsoft.Windows.AI.MachineLearning.dll"],
        "linux-x64": ["foundry", "foundrylocald", "libfoundry_local.so", "libonnxruntime.so",
                      "libonnxruntime-genai.so", "libonnxruntime_providers_shared.so"],
        "osx-arm64": ["foundry", "foundrylocald", "libfoundry_local.dylib", "libonnxruntime.dylib",
                      "libonnxruntime-genai.dylib"],
    }
    PAYLOADS["win-arm64"] = PAYLOADS["win-x64"]
    PAYLOADS["linux-arm64"] = PAYLOADS["linux-x64"]

    def test_five_rids_keep_required_payload_and_reject_missing_libraries(self):
        for rid, names in self.PAYLOADS.items():
            with self.subTest(rid=rid):
                verify_inventory(names + ["Microsoft.ML.OnnxRuntime.dll", "onnxruntime.lib", "foundry_local.pdb"], rid)
                for missing in names:
                    with self.assertRaisesRegex(ValueError, "missing="):
                        verify_inventory([n for n in names if n != missing], rid)

    def test_five_rids_reject_foreign_native_assets(self):
        for rid, names in self.PAYLOADS.items():
            foreign = "libonnxruntime.so" if rid.startswith("win-") else "onnxruntime.dll"
            with self.subTest(rid=rid), self.assertRaisesRegex(ValueError, "foreign="):
                verify_inventory(names + [foreign], rid)

    def test_final_tarball_detects_windows_ort_and_genai_but_allows_managed_dlls(self):
        for foreign in (None, "onnxruntime.dll", "onnxruntime_providers_shared.dll", "onnxruntime-genai.dll"):
            with self.subTest(foreign=foreign), tempfile.TemporaryDirectory() as temp:
                path = Path(temp) / "foundry.tar.gz"
                names = self.PAYLOADS["linux-x64"] + ["Microsoft.ML.OnnxRuntime.dll"]
                if foreign:
                    names = names + [foreign]
                with tarfile.open(path, "w:gz") as archive:
                    for name in names:
                        item = tarfile.TarInfo("foundry/lib/" + name)
                        item.size = 1
                        archive.addfile(item, io.BytesIO(b"x"))
                if foreign:
                    with self.assertRaisesRegex(ValueError, foreign):
                        verify_inventory(inventory(path), "linux-x64")
                else:
                    verify_inventory(inventory(path), "linux-x64")

    def test_final_msix_and_directory_inventory(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            path = root / "foundry.msix"
            with zipfile.ZipFile(path, "w") as archive:
                for name in self.PAYLOADS["win-arm64"]:
                    archive.writestr("VFS/bin/" + name, b"x")
                    (root / name).write_bytes(b"x")
            verify_inventory(inventory(path), "win-arm64")
            verify_inventory(inventory(root), "win-arm64")

    def test_final_macos_zip_inventory(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "foundry.zip"
            with zipfile.ZipFile(path, "w") as archive:
                for name in self.PAYLOADS["osx-arm64"]:
                    archive.writestr("foundry-cli-osx-arm64/bin/" + name, b"x")
            verify_inventory(inventory(path), "osx-arm64")

    def test_missing_path_fails(self):
        with tempfile.TemporaryDirectory() as temp, self.assertRaises(ValueError):
            inventory(Path(temp) / "missing")

    def test_pkg_inventory_checks_expanded_payload_not_metadata(self):
        def expand(command, check):
            self.assertEqual(command[:2], ["pkgutil", "--expand-full"])
            self.assertTrue(check)
            root = Path(command[-1])
            payload = root / "component.pkg" / "Payload" / "usr" / "local" / "lib"
            payload.mkdir(parents=True)
            for name in self.PAYLOADS["osx-arm64"]:
                (payload / name).write_bytes(b"x")
            (root / "onnxruntime.dll").write_bytes(b"not payload")

        with patch("verify_inventory.subprocess.run", side_effect=expand):
            verify_inventory(inventory("foundry.pkg"), "osx-arm64")


class PackageVersionTests(unittest.TestCase):
    def test_build_reads_one_declared_version_without_a_fallback(self):
        with tempfile.TemporaryDirectory() as temp:
            props = Path(temp) / "Directory.Build.props"
            with patch("build.DIRECTORY_BUILD_PROPS", props):
                with self.assertRaisesRegex(ValueError, "Cannot read the CLI version"):
                    build.read_version_from_props()
                for version in ("", "<Version />", "<Version>2.3.4</Version><Version>3.4.5</Version>"):
                    with self.subTest(version=version):
                        props.write_text(f"<Project><PropertyGroup>{version}</PropertyGroup></Project>", encoding="utf-8")
                        with self.assertRaisesRegex(ValueError, "Expected one non-empty"):
                            build.read_version_from_props()
                props.write_text("<Project><PropertyGroup><Version> 2.3.4 </Version></PropertyGroup></Project>",
                                 encoding="utf-8")
                self.assertEqual(build.read_version_from_props(), "2.3.4")

    def test_windows_preserves_asset_version_and_normalizes_manifest(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            publish = root / "publish"
            publish.mkdir()
            (publish / "foundry.exe").write_bytes(b"cli")
            (publish / "foundrylocald.exe").write_bytes(b"daemon")
            notices = publish / "notices"
            notices.mkdir()
            (notices / "runtime.txt").write_bytes(b"notice")
            makeappx = root / "makeappx.exe"
            makeappx.touch()
            output = root / "out"
            args = [
                "package.py", "--publish-dir", str(publish), "--version", "0.12.1-rc.1+build.2",
                "--output-dir", str(output), "--makeappx", str(makeappx),
            ]

            def pack(command, **kwargs):
                staging = Path(command[command.index("/d") + 1])
                self.assertIn('Version="0.12.1.0"', (staging / "AppxManifest.xml").read_text(encoding="utf-8"))
                self.assertEqual((staging / "notices/runtime.txt").read_bytes(), b"notice")
                Path(command[command.index("/p") + 1]).write_bytes(b"msix")
                return subprocess.CompletedProcess(command, 0, "", "")

            with patch("sys.argv", args), patch.object(windows_package.subprocess, "run", side_effect=pack):
                self.assertEqual(windows_package.main(), 0)
            self.assertTrue((output / "foundry-0.12.1-rc.1+build.2-win-x64.msix").is_file())

            args[args.index("--version") + 1] = "0.12.65536"
            with patch("sys.argv", args), patch.object(windows_package.subprocess, "run") as run:
                self.assertEqual(windows_package.main(), 2)
                run.assert_not_called()

    def test_build_rejects_unsafe_version_before_publishing(self):
        for version in ("/../../escaped", ""):
            with self.subTest(version=version), tempfile.TemporaryDirectory() as temp:
                output = Path(temp) / "dist"
                args = argparse.Namespace(
                    rid="win-x64", configuration="Release", version=version,
                    output_dir=str(output), package_output_dir=str(Path(temp) / "packages"),
                    projects=["cli", "daemon"], extra=[], clean=False, test=False, package=True,
                )
                with patch("build.parse_args", return_value=args), patch(
                    "build.dotnet_publish", side_effect=AssertionError("publish started")
                ):
                    self.assertEqual(build.main(), 2)
                self.assertFalse(output.exists())

    def test_packagers_reject_unsafe_versions_before_creating_packages(self):
        scripts = (
            Path(__file__).resolve().parent / "windows" / "package.py",
            Path(__file__).resolve().parent / "macos" / "package.py",
            Path(__file__).resolve().parent / "linux" / "package.py",
        )
        for version in ("/../../escaped", r"..\..\escaped", "0.12.1:bad", "0.12.1 bad", ""):
            for script in scripts:
                with self.subTest(version=version, script=script), tempfile.TemporaryDirectory() as temp:
                    root = Path(temp)
                    binary = root / "foundry"
                    binary.write_bytes(b"stub")
                    result = subprocess.run(
                        [sys.executable, str(script), "--binary-path", str(binary),
                         "--version", version, "--output-dir", str(root / "out")],
                        capture_output=True, text=True,
                    )
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn("Invalid package version", result.stderr)
                    self.assertFalse((root / "out").exists())
                    self.assertFalse((root / "escaped-win-x64.msix").exists())
                    self.assertFalse((root / "escaped-linux-x64.tar.gz").exists())

    def test_linux_packager_preserves_valid_prerelease_version(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            binary = root / "foundry"
            binary.write_bytes(b"stub")
            version = "0.12.1-rc.1+build.2"
            result = subprocess.run(
                [sys.executable, str(Path(__file__).resolve().parent / "linux" / "package.py"),
                 "--binary-path", str(binary), "--version", version,
                 "--output-dir", str(root / "out")],
                capture_output=True, text=True,
            )
            self.assertEqual(result.returncode, 0, result.stderr)
            archive = root / "out" / f"foundry-{version}-linux-x64.tar.gz"
            with tarfile.open(archive) as package:
                self.assertIn(f"foundry-{version}-linux-x64/lib/foundry", package.getnames())

    def test_linux_packager_ships_notices_from_full_publish_tree(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            publish = root / "publish"
            publish.mkdir()
            (publish / "foundry").write_bytes(b"cli")
            (publish / "foundrylocald").write_bytes(b"daemon")
            (publish / "notices").mkdir()
            (publish / "notices/runtime.txt").write_bytes(b"notice")
            result = subprocess.run(
                [sys.executable, str(Path(__file__).resolve().parent / "linux" / "package.py"),
                 "--publish-dir", str(publish), "--version", "0.12.1",
                 "--output-dir", str(root / "out")],
                capture_output=True, text=True,
            )
            self.assertEqual(result.returncode, 0, result.stderr)
            with tarfile.open(root / "out/foundry-0.12.1-linux-x64.tar.gz") as package:
                self.assertEqual(package.extractfile("foundry-0.12.1-linux-x64/lib/notices/runtime.txt").read(), b"notice")


if __name__ == "__main__":
    unittest.main()
