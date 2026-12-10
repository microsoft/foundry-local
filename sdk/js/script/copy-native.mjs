// Dev-time only. Copies foundry_local.{dll,so,dylib} AND its ORT/GenAI/WinML
// siblings from sdk/cpp/build/<Platform>/<Config>/bin[/<Config>]/
// into sdk/js/prebuilds/<process.platform>-<process.arch>/ so
// `npm test` works locally without the developer having to configure
// Configuration.libraryPath or set env vars.
//
// NOT used by CI publish — see pack-prebuilds.mjs. The published npm tarball
// only ships foundry_local.{dll,so,dylib}; ORT/GenAI/WinML are the user's
// responsibility at runtime per the libraryPath contract.
import { chmodSync, copyFileSync, existsSync, mkdirSync, readdirSync, rmSync, statSync, symlinkSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

import { cppBuildConfig, resolveCppRuntimeBinDir } from "./native-build-layout.mjs";

const here = fileURLToPath(new URL(".", import.meta.url));
const pkgRoot = resolve(here, "..");
const sourceDir = resolveCppRuntimeBinDir();

if (!existsSync(sourceDir)) {
  console.error(`[copy-native] source directory not found: ${sourceDir}`);
  console.error("[copy-native] From the repository root, build the C++ SDK first:");
  console.error(`[copy-native]   python sdk/cpp/build.py --configure --build --config ${cppBuildConfig}`);
  process.exit(1);
}

const destDir = resolve(pkgRoot, "prebuilds", `${process.platform}-${process.arch}`);
mkdirSync(destDir, { recursive: true });

// Files to copy: the foundry_local shared lib + its sibling runtime deps
// (ORT, ORT-GenAI, and on Windows the WinML 2.x reg-free runtime DLL). The
// addon's process must be able to resolve foundry_local's load-time deps
// via the OS default search (which on Windows includes the addon's own
// directory, on POSIX is satisfied by our rpath of $ORIGIN/@loader_path).
const wanted = (() => {
  if (process.platform === "win32") {
    return [
      "foundry_local.dll",
      "onnxruntime.dll",
      "onnxruntime-genai.dll",
      "onnxruntime_providers_shared.dll",
      "Microsoft.Windows.AI.MachineLearning.dll",
    ];
  }
  if (process.platform === "darwin") {
    // Copy the versioned ORT soname (libonnxruntime.1.dylib) — the name libfoundry_local
    // records. The C++ build stages it as a symlink; copyFileSync dereferences it. The
    // unversioned alias is added as a symlink after the copy loop (see below).
    return ["libfoundry_local.dylib", "libonnxruntime.1.dylib", "libonnxruntime-genai.dylib"];
  }
  return ["libfoundry_local.so", "libonnxruntime.so.1", "libonnxruntime.so", "libonnxruntime-genai.so"];
})();

let copied = 0;
const available = new Set(readdirSync(sourceDir));
const host = process.platform === "win32" ? "foundry-local-host.exe" : "foundry-local-host";
for (const required of [host, "foundry-local-runtime.json"]) {
  if (!available.has(required)) {
    throw new Error(`[copy-native] required runtime payload not found: ${required}`);
  }
  wanted.push(required);
}
for (const file of wanted) {
  if (!available.has(file)) {
    // Skip optional deps not produced on this platform (e.g. the Windows ML
    // runtime only exists in Windows builds).
    continue;
  }
  const src = resolve(sourceDir, file);
  const dst = resolve(destDir, file);
  copyFileSync(src, dst);
  if (file === "foundry-local-host") chmodSync(dst, 0o755);
  const size = statSync(dst).size;
  console.log(`[copy-native] ${file} (${size} bytes)`);
  copied += 1;
}

if (copied === 0) {
  console.error(`[copy-native] No expected files found in ${sourceDir}`);
  process.exit(1);
}

// On macOS, expose the unversioned ORT name as a symlink to the versioned file we
// copied. onnxruntime-genai references ORT under the unversioned name, and macOS dyld
// keys loaded images by path; one physical file under both names keeps the process to a
// single ORT image (two would abort in ORT's global teardown on exit).
if (process.platform === "darwin") {
  const versioned = resolve(destDir, "libonnxruntime.1.dylib");
  const unversioned = resolve(destDir, "libonnxruntime.dylib");
  if (existsSync(versioned)) {
    rmSync(unversioned, { force: true });
    symlinkSync("libonnxruntime.1.dylib", unversioned);
    console.log("[copy-native] linked libonnxruntime.dylib -> libonnxruntime.1.dylib");
  }
}

console.log(`[copy-native] Copied ${copied} file(s) to ${destDir}`);
