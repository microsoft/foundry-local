# Packaging Guide

How to build and package Foundry CLI for each platform.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) specified in [`global.json`](../global.json)
- Python 3.8+
- **Windows:** [Windows SDK](https://developer.microsoft.com/windows/downloads/windows-sdk/) (provides `makeappx.exe` for MSIX)
- **macOS:** Xcode Command Line Tools (provides `pkgbuild` / `productbuild`)

## Package Formats

| Platform | Format | Tool | Contents |
|----------|--------|------|----------|
| Windows (x64 / arm64) | `.msix` | `makeappx.exe` | Full publish tree + AppxManifest + assets |
| macOS (arm64) | `.pkg`, `.zip` | `pkgbuild` / `productbuild` / `zip` | PKG installs the publish tree; ZIP contains `foundry-cli-osx-arm64/bin/` for portable use |
| Linux (x64 / arm64) | `.tar.gz` | Python `tarfile` | Publish tree under `lib/` + `install.sh` |

> Each packager takes the **full AOT publish directory** (`--publish-dir`). The
> publish tree contains `foundry(.exe)` plus all native runtime dependencies
> (Foundry SDK, ONNX Runtime, and other platform runtime libraries) —
> packaging only the executable produces an installer that
> can't actually run.
> It also includes versioned third-party notices under `notices/`.

Build and publish outputs are centralized under `artifacts/` by
`Directory.Build.props`. Regular build outputs land in `artifacts/bin/`,
intermediate outputs in `artifacts/obj/`, and publish outputs in
`artifacts/publish/Foundry.Cli/<configuration>_<rid>/`.

## Building & Packaging Locally

### One-shot: `build.py`

The repo-root `build.py` automates publish + merge + (optional) packaging in a
cross-platform way. It publishes both `Foundry.Cli` and `Foundry.Daemon` for
the chosen RID and merges them into a single self-contained folder
(`artifacts/dist/<rid>/`) so `foundry(.exe)` and `foundrylocald(.exe)` ship
side-by-side with their native runtime deps.

```bash
# Default: publish for the host RID into artifacts/dist/<rid>
python build.py

# Cross-publish for another RID
python build.py --rid linux-x64

# Run unit tests first, then publish, then build the platform package
python build.py --test --package

# One-off build and package version
python build.py --package --version 1.2.3 --output-dir artifacts/custom
```

To bump the CLI release, update `<Version>` in
[`Directory.Build.props`](../Directory.Build.props). Both executables and
`build.py --package` use it. `build.py --version` overrides it for one build and
its package.
An MSIX manifest uses the numeric part padded to four fields; the archive name
still includes any prerelease or build suffix.

Useful flags: `--clean`, `--projects cli`,
`--configuration Debug`, and `--extra <dotnet publish args>`. Windows MSIX
and macOS `.pkg` packaging require running on the matching host OS.
Every successful merge replaces the merged output directory, removing stale files.
Use a dedicated output directory, not a directory containing unrelated files.
`--clean` additionally removes prior project publish outputs before building.
Package versions must contain only ASCII letters, digits, `.`, `-`, `_`, or `+`;
invalid versions are rejected before publish or package creation.

The recipes below use `build.py` to produce the required merged CLI + daemon
publish tree, then invoke `package.py` directly. The package versions shown are
examples; pass the actual build version when packaging an existing publish tree.

### Windows x64

```powershell
# Publish and merge the CLI, private daemon, and native runtime DLLs
python build.py --rid win-x64

# Package the entire publish dir as an MSIX
python packaging/windows/package.py `
  --publish-dir artifacts/dist/win-x64 `
  --version 0.12.1 `
  --output-dir artifacts
```

### Windows arm64 (cross-compile from x64)

```powershell
python build.py --rid win-arm64

python packaging/windows/package.py `
  --publish-dir artifacts/dist/win-arm64 `
  --version 0.12.1 `
  --output-dir artifacts `
  --rid win-arm64
```

### macOS arm64

```bash
python3 build.py --rid osx-arm64

python3 packaging/macos/package.py \
  --publish-dir artifacts/dist/osx-arm64 \
  --version 0.12.1 \
  --output-dir artifacts
```

For signed distribution, pass `--sign-identity "Developer ID Installer: ..."`.

macOS payload preparation sets executable permissions on both binaries and adds
the relative `libonnxruntime.1.dylib` alias required by the bundled runtime.
ZIP creation uses `zip -ry` to preserve symlinks; PKG staging preserves them too.
Prepare the shared payload before code signing, without modifying dylib contents.

Verify a final ZIP or PKG without installing it:

```bash
python3 packaging/macos/payload.py --verify-package artifacts/foundry-0.11.0-osx-arm64.zip
python3 packaging/macos/payload.py --verify-package artifacts/foundry-0.11.0-osx-arm64.pkg
```

Verification extracts the final artifact, requires the exact relative runtime
symlink, checks executable permissions and Mach-O dependencies in both executables
and all three runtime dylibs with `otool`, and loads ORT, GenAI, and Foundry in a fresh
subprocess on Apple Silicon with `DYLD_*` overrides removed. Intel macOS hosts
report explicitly that the native-load check cannot run; Apple Silicon validation
is required before release. CI verifies both final formats after signing.

### Linux x64

```bash
python3 build.py --rid linux-x64

python3 packaging/linux/package.py \
  --publish-dir artifacts/dist/linux-x64 \
  --version 0.12.1 \
  --output-dir artifacts \
  --rid linux-x64
```

### Linux arm64

```bash
python3 build.py --rid linux-arm64 \
  --extra -p:ObjCopyName=aarch64-linux-gnu-objcopy

python3 packaging/linux/package.py \
  --publish-dir artifacts/dist/linux-arm64 \
  --version 0.12.1 \
  --output-dir artifacts \
  --rid linux-arm64
```

> **Tip:** PDBs and import libs (`*.pdb`, `*.lib`) are skipped automatically by
> all three packagers (CI strips them from the publish dir before upload too).
> The legacy `--binary-path` flag still works for back-compat but should not be
> used in production — the resulting package will be missing native deps.

## Testing Packages

### Windows (MSIX)

The checked-in manifest uses Microsoft's package identity. The local packager
does not sign MSIX files. To install a custom MSIX, use a publisher identity
that matches your own trusted signing certificate. To test plain build output
without packaging, run `artifacts/dist/win-x64/foundry.exe` instead.

```powershell
# Install a signed MSIX
Add-AppxPackage -Path artifacts/foundry-0.12.1-win-x64.msix

# Test
foundry --help

# Uninstall
Get-AppxPackage -Name Microsoft.FoundryLocal | Remove-AppxPackage
```

### macOS (.pkg)

```bash
# Install
sudo installer -pkg artifacts/foundry-0.12.1-osx-arm64.pkg -target /

# Test
foundry --help

# Uninstall
sudo rm /usr/local/bin/foundry
sudo rm -rf /usr/local/lib/foundry-cli
sudo pkgutil --forget com.microsoft.foundry-cli
```

### Linux (.tar.gz)

```bash
tar xzf artifacts/foundry-0.12.1-linux-x64.tar.gz
cd foundry-0.12.1-linux-x64
./foundry --help          # test binary directly
sudo bash install.sh      # install to /usr/local/bin
```

## CI

GitHub Actions runs CLI tests against the SDK runtime built in the same run.
It does not build, sign, or publish installer packages. Use the commands above
to create packages locally. Configure a NuGet package source for local builds.

The daemon excludes ORT and GenAI's legacy `build` assets so NuGet selects native
assets for the target RID instead of copying Windows libraries based on the host.
Third-party notices are copied from the resolved package paths and named with
their resolved versions, so dependency updates do not require separate notice
path updates.
