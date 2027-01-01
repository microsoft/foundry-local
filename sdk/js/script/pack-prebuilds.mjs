// CI-only. Stages the foundry_local shared library — and, on Windows, the
// reg-free WinML 2.x runtime DLL (Microsoft.Windows.AI.MachineLearning.dll) —
// into prebuilds/ for npm publish. ORT / ORT-GenAI are NOT bundled; the
// install-native.cjs postinstall hook fetches them from NuGet on the user's
// machine (see ort-loading-contract.instructions.md). The .node addon itself
// is already produced into prebuilds/<plat>-<arch>/ by `node-gyp rebuild`.
//
// The prepack hook separately stages sdk/deps_versions.json next to
// package.json so the tarball carries the native dependency versions.
import { chmodSync, copyFileSync, existsSync, mkdirSync, readdirSync, statSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

import { cppBuildConfig, resolveCppRuntimeBinDir } from "./native-build-layout.mjs";

const here = fileURLToPath(new URL(".", import.meta.url));
const pkgRoot = resolve(here, "..");
const sourceDir = resolveCppRuntimeBinDir();

if (!existsSync(sourceDir)) {
  console.error(`[pack-prebuilds] source directory not found: ${sourceDir}`);
  console.error("[pack-prebuilds] From the repository root, build the C++ SDK first:");
  console.error(`[pack-prebuilds]   python sdk/cpp/build.py --configure --build --config ${cppBuildConfig}`);
  process.exit(1);
}

const destDir = resolve(pkgRoot, "prebuilds", `${process.platform}-${process.arch}`);
mkdirSync(destDir, { recursive: true });

// foundry_local is required; ORT/GenAI siblings are excluded (fetched at install
// time). The WinML EP catalog DLL is an optional sibling bundled on Windows.
const wanted = (() => {
  if (process.platform === "win32") return ["foundry_local.dll"];
  if (process.platform === "darwin") return ["libfoundry_local.dylib"];
  return ["libfoundry_local.so"];
})();

// Optional native siblings — copied when present, skipped (with a warning) when
// not. The reg-free WinML 2.x runtime ships next to foundry_local.dll on Windows
// so WinML hardware EPs work out of the box without an install-time download.
const optional = process.platform === "win32" ? ["Microsoft.Windows.AI.MachineLearning.dll"] : [];
const host = process.platform === "win32" ? "foundry-local-host.exe" : "foundry-local-host";
wanted.push(host, "foundry-local-runtime.json");

let copied = 0;
const available = new Set(readdirSync(sourceDir));
for (const file of wanted) {
  if (!available.has(file)) {
    console.error(`[pack-prebuilds] required file not found in source: ${file}`);
    process.exit(1);
  }
  const src = resolve(sourceDir, file);
  const dst = resolve(destDir, file);
  copyFileSync(src, dst);
  if (file === "foundry-local-host") chmodSync(dst, 0o755);
  const size = statSync(dst).size;
  console.log(`[pack-prebuilds] ${file} (${size} bytes)`);
  copied += 1;
}

for (const file of optional) {
  if (!available.has(file)) {
    console.warn(`[pack-prebuilds] optional file not found, skipping: ${file}`);
    continue;
  }
  const src = resolve(sourceDir, file);
  const dst = resolve(destDir, file);
  copyFileSync(src, dst);
  const size = statSync(dst).size;
  console.log(`[pack-prebuilds] ${file} (${size} bytes)`);
  copied += 1;
}

console.log(`[pack-prebuilds] Copied ${copied} file(s) to ${destDir}`);
