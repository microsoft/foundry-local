# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory


def run(probe, library, build_dir):
    winml_name = "Microsoft.Windows.AI.MachineLearning.dll"
    with TemporaryDirectory(prefix="winml-loading-", dir=build_dir) as temporary_dir:
        root = Path(temporary_dir)
        isolated_probe = root / probe.name
        shutil.copy2(probe, isolated_probe)
        sdk_dir = root / "sdk"
        sdk_dir.mkdir()
        for name in (library.name, "onnxruntime.dll", "onnxruntime-genai.dll"):
            shutil.copy2(library.parent / name, sdk_dir / name)

        def check(case, expected, *args):
            print(f"Checking WinML: {case}", flush=True)
            subprocess.run(
                [isolated_probe, sdk_dir / library.name, root / case, "--expect-winml", expected, *args],
                cwd=root, check=True, timeout=60,
            )

        bundled = sdk_dir / winml_name
        shutil.copy2(library.parent / winml_name, bundled)
        check("bundled", bundled)

        registered_dir = root / "registered"
        registered_dir.mkdir()
        registered = registered_dir / winml_name
        bundled.rename(registered)
        check("registered-directory", registered, registered_dir)

        system_winml = Path(os.environ["SystemRoot"]) / "System32" / winml_name
        if system_winml.is_file():
            print("Skipping missing-WinML case: this system has WinML installed", flush=True)
        else:
            check("missing", "")


if __name__ == "__main__":
    run(*(Path(path).resolve() for path in sys.argv[1:]))
