# Copilot Instructions — Foundry Local SDK

## Persistent Knowledge

Prefer `.github/instructions/*.instructions.md` files to capture durable architectural facts, conventions, and domain knowledge. Each file should have a `description` (for on-demand discovery) and optionally `applyTo` (for file-glob auto-attachment). Keep facts concise and actionable.

## File Hygiene

- **Temporary and scratch files** (test logs, coverage reports, build artifacts, diagnostic outputs) must be created inside the build output directory (e.g., `sdk/cpp/build/`) so they are ignored by `.gitignore`. Never create them in the repo root or source directories.
- If a command produces output files, direct them to the build directory or a `TestResults/` subdirectory (also gitignored).

## Repository Structure

The Foundry Local SDK lives under `sdk/`:

- `sdk/cpp/` — C++ SDK (active development, the focus of most agent work)
- `sdk/cs/` — C# SDK
- `sdk/js/` — JavaScript/TypeScript SDK
- `sdk/python/` — Python SDK
- `sdk/java/` — Java SDK
- `sdk/rust/` — Rust SDK

## C++ SDK Build

- Build system: CMake + vcpkg
- **Always build via `python sdk/cpp/build.py`.** Never invoke `cmake --build` directly and never pass `--build_dir`. Either bypass produces a non-platform-segmented output path (`build/Debug/...` instead of `build/Windows/Debug/...`) that breaks the C# tests, which load the native via an absolute path baked into `foundry_local.native.cfg`. See the [C++ build instructions](instructions/cpp-build.instructions.md).
- Build output: `sdk/cpp/build/<Windows|Linux|macOS>/<Config>/` (gitignored)
- Tests: Google Test, discovered via `gtest_discover_tests`

## C++ SDK Testing

- **Always use `--gtest_filter`** when verifying specific test fixes. The full integration suite takes ~10 minutes due to model loading.
  - Single test: `.\sdk_integration_tests.exe --gtest_filter="ModelFixture.TestName"`
  - Multiple tests: `--gtest_filter="Test1:Test2:Test3"`
- Test binaries are in `sdk/cpp/build/Windows/RelWithDebInfo/bin/RelWithDebInfo/`
- `sdk_integration_tests.exe` — integration tests (loads models via SharedTestEnv, slow startup)
- `foundry_local_tests.exe` — unit tests (no model loading, fast)

## C++ Code Style

- **Line length limit: 120 characters.** Use the full width for code and comments.
