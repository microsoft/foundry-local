from pathlib import Path
from contextlib import contextmanager
import os
import subprocess
import tempfile
import unittest
from unittest.mock import call, patch

from macos.payload import prepare_payload, verify_package, verify_payload
from macos import package as macos_package


class MacPayloadTests(unittest.TestCase):
    @contextmanager
    def runtime_alias(self, target="libonnxruntime.dylib"):
        with patch("macos.payload.Path.is_symlink", return_value=True), patch(
            "macos.payload.os.readlink", return_value=target
        ):
            yield

    def make_payload(self, root):
        for name in ("foundry", "foundrylocald", "libfoundry_local.dylib",
                     "libonnxruntime.dylib", "libonnxruntime-genai.dylib"):
            (root / name).write_bytes(b"binary")
        for name in ("foundry", "foundrylocald"):
            (root / name).chmod(0o755)
        return root

    def test_preparation_sets_both_executables_and_supplies_runtime_alias(self):
        with tempfile.TemporaryDirectory() as temp:
            root = self.make_payload(Path(temp))
            with patch("macos.payload.Path.symlink_to") as symlink, patch(
                "macos.payload.Path.chmod", autospec=True
            ) as chmod:
                prepare_payload(root)
            symlink.assert_called_once_with("libonnxruntime.dylib")
            self.assertEqual(chmod.call_args_list, [
                call(root / "foundry", 0o755), call(root / "foundrylocald", 0o755),
            ])

    def test_preparation_preserves_existing_relative_alias(self):
        with tempfile.TemporaryDirectory() as temp:
            root = self.make_payload(Path(temp))
            with patch("macos.payload.Path.is_symlink", return_value=True), patch(
                "macos.payload.Path.readlink", return_value=Path("libonnxruntime.dylib")
            ), patch("macos.payload.Path.symlink_to") as symlink:
                prepare_payload(root)
            symlink.assert_not_called()

    def test_preparation_rejects_conflicting_alias(self):
        with tempfile.TemporaryDirectory() as temp:
            root = self.make_payload(Path(temp))
            (root / "libonnxruntime.1.dylib").write_bytes(b"wrong library")
            with self.assertRaisesRegex(ValueError, "alias"):
                prepare_payload(root)

    def test_dependency_verification_rejects_missing_versioned_runtime(self):
        with tempfile.TemporaryDirectory() as temp:
            root = self.make_payload(Path(temp))
            output = "library:\n\t@rpath/libonnxruntime.1.dylib (compatibility version 1.0.0)\n"
            with self.runtime_alias(), patch("macos.payload.subprocess.check_output", return_value=output):
                with self.assertRaisesRegex(ValueError, "libonnxruntime.1.dylib"):
                    verify_payload(root, load=False)

    def test_dependency_verification_accepts_packaged_dependency(self):
        with tempfile.TemporaryDirectory() as temp:
            root = self.make_payload(Path(temp))
            output = "library:\n\t@rpath/libonnxruntime.dylib (compatibility version 1.0.0)\n"
            with self.runtime_alias(), patch("macos.payload.subprocess.check_output", return_value=output) as inspect:
                verify_payload(root, load=False)
            self.assertEqual([Path(args.args[0][-1]).name for args in inspect.call_args_list], [
                "foundry", "foundrylocald", "libonnxruntime.dylib",
                "libonnxruntime-genai.dylib", "libfoundry_local.dylib",
            ])

    def test_dependency_verification_rejects_build_machine_absolute_path(self):
        with tempfile.TemporaryDirectory() as temp:
            root = self.make_payload(Path(temp))
            output = "library:\n\t/Users/build/libonnxruntime.1.dylib (compatibility version 1.0.0)\n"
            with self.runtime_alias(), patch("macos.payload.subprocess.check_output", return_value=output):
                with self.assertRaisesRegex(ValueError, "outside packaged payload"):
                    verify_payload(root, load=False)

    def test_verification_rejects_missing_or_regular_file_alias_before_inspecting_dependencies(self):
        for regular_file in (False, True):
            with self.subTest(regular_file=regular_file), tempfile.TemporaryDirectory() as temp:
                root = self.make_payload(Path(temp))
                if regular_file:
                    (root / "libonnxruntime.1.dylib").write_bytes(b"binary")
                with patch("macos.payload.subprocess.check_output") as inspect:
                    with self.assertRaisesRegex(ValueError, "relative ONNX Runtime alias"):
                        verify_payload(root, load=False)
                inspect.assert_not_called()

    def test_verification_rejects_retargeted_or_noncanonical_alias(self):
        for target in ("libfoundry_local.dylib", "/absolute/libonnxruntime.dylib",
                       "./libonnxruntime.dylib", "missing.dylib"):
            with self.subTest(target=target), tempfile.TemporaryDirectory() as temp:
                root = self.make_payload(Path(temp))
                with self.runtime_alias(target), patch("macos.payload.subprocess.check_output") as inspect:
                    with self.assertRaisesRegex(ValueError, "relative ONNX Runtime alias"):
                        verify_payload(root, load=False)
                inspect.assert_not_called()

    def test_verification_rejects_unresolved_and_build_machine_dependencies_in_each_executable(self):
        for name in ("foundry", "foundrylocald"):
            for dependency in ("@rpath/missing.dylib", "/Users/build/libonnxruntime.dylib"):
                with self.subTest(name=name, dependency=dependency), tempfile.TemporaryDirectory() as temp:
                    root = self.make_payload(Path(temp))

                    def dependencies(command, **kwargs):
                        if Path(command[-1]).name == name:
                            return f"executable:\n\t{dependency} (compatibility version 1.0.0)\n"
                        return "library:\n"

                    with self.runtime_alias(), patch(
                        "macos.payload.subprocess.check_output", side_effect=dependencies
                    ):
                        with self.assertRaisesRegex(ValueError, name + ":"):
                            verify_payload(root, load=False)

    @unittest.skipIf(os.name == "nt", "POSIX symlink and executable modes require a Unix host")
    def test_pkg_staging_preserves_relative_alias_and_executable_modes(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            publish = root / "publish"
            publish.mkdir()
            self.make_payload(publish)
            prepare_payload(publish)
            prepare_payload(publish)
            with patch("macos.payload.subprocess.check_output", return_value="library:\n"):
                verify_payload(publish, load=False)
            output = root / "out"

            def package(command, **kwargs):
                if command[0] == "pkgbuild":
                    staging = Path(command[command.index("--root") + 1]) / "usr/local/lib/foundry-cli"
                    alias = staging / "libonnxruntime.1.dylib"
                    self.assertTrue(alias.is_symlink())
                    self.assertEqual(alias.readlink(), Path("libonnxruntime.dylib"))
                    self.assertEqual(alias.read_bytes(), b"binary")
                    for name in ("foundry", "foundrylocald"):
                        self.assertTrue((staging / name).stat().st_mode & 0o111)
                Path(command[-1]).write_bytes(b"package")
                return subprocess.CompletedProcess(command, 0, "", "")

            with patch("sys.platform", "darwin"), patch("sys.argv", [
                "package.py", "--publish-dir", str(publish), "--version", "0.11.0",
                "--output-dir", str(output),
            ]), patch.object(macos_package.subprocess, "run", side_effect=package):
                self.assertEqual(macos_package.main(), 0)

    def test_native_load_uses_absolute_payload_paths_without_dyld_overrides(self):
        with tempfile.TemporaryDirectory() as temp:
            root = self.make_payload(Path(temp)).resolve()
            with self.runtime_alias(), patch("macos.payload.subprocess.check_output", return_value="library:\n"), patch(
                "macos.payload.subprocess.run"
            ) as run, patch.dict("os.environ", {"DYLD_LIBRARY_PATH": "/build/runtime"}):
                verify_payload(root, load=True)
            args, kwargs = run.call_args
            self.assertEqual(args[0][-3:], [str(root / name) for name in (
                "libonnxruntime.dylib", "libonnxruntime-genai.dylib", "libfoundry_local.dylib",
            )])
            self.assertNotIn("DYLD_LIBRARY_PATH", kwargs["env"])
            self.assertNotEqual(Path(kwargs["cwd"]), root)
            self.assertTrue(kwargs["check"])

    def test_zip_and_pkg_are_verified_after_extraction(self):
        for extension in ("zip", "pkg"):
            with self.subTest(extension=extension), tempfile.TemporaryDirectory() as temp:
                path = Path(temp) / f"foundry.{extension}"

                def extract(command, **kwargs):
                    self.make_payload(Path(command[-1]))

                with patch("macos.payload.subprocess.run", side_effect=extract), patch(
                    "macos.payload.verify_payload"
                ) as verify, patch("macos.payload.platform.machine", return_value="arm64"):
                    if extension == "pkg":
                        def expand(command, **kwargs):
                            Path(command[-1]).mkdir()
                            extract(command, **kwargs)
                        with patch("macos.payload.subprocess.run", side_effect=expand):
                            verify_package(path)
                    else:
                        verify_package(path)
                self.assertTrue(verify.call_args.kwargs["load"])

    def test_package_discovery_ignores_dsym_debug_files(self):
        for extension in ("zip", "pkg"):
            with self.subTest(extension=extension), tempfile.TemporaryDirectory() as temp:
                path = Path(temp) / f"foundry.{extension}"
                roots = []

                def extract(command, **kwargs):
                    extracted = Path(command[-1])
                    root = extracted / ("foundry-cli-osx-arm64/bin" if extension == "zip"
                                        else "foundry-component.pkg/Payload/usr/local/lib/foundry-cli")
                    root.mkdir(parents=True)
                    self.make_payload(root)
                    for name in ("foundry", "foundrylocald"):
                        symbols = root / f"{name}.dSYM" / "Contents" / "Resources" / "DWARF"
                        symbols.mkdir(parents=True)
                        (symbols / name).write_bytes(b"debug symbols")
                    roots.append(root.resolve())

                with patch("macos.payload.subprocess.run", side_effect=extract), patch(
                    "macos.payload.verify_payload"
                ) as verify, patch("macos.payload.platform.machine", return_value="arm64"):
                    verify_package(path)
                verify.assert_called_once_with(roots[0], load=True)

    def test_package_discovery_still_rejects_multiple_daemon_payloads(self):
        with tempfile.TemporaryDirectory() as temp:
            def extract(command, **kwargs):
                for name in ("first", "second"):
                    root = Path(command[-1]) / name
                    root.mkdir()
                    self.make_payload(root)

            with patch("macos.payload.subprocess.run", side_effect=extract), patch(
                "macos.payload.verify_payload"
            ) as verify:
                with self.assertRaisesRegex(ValueError, "found 2"):
                    verify_package(Path(temp) / "foundry.zip")
            verify.assert_not_called()

if __name__ == "__main__":
    unittest.main()
