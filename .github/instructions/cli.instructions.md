---
description: "Foundry Local CLI build, dependency boundaries, and test guidance."
applyTo: "cli/**"
---
# Foundry Local CLI

- `Foundry.Cli` depends on `Foundry.DaemonClient` and `Foundry.Core`, not `Foundry.Daemon`. The daemon owns SDK dependencies and exposes CLI-owned DTOs over IPC. Resolving CLI services must not start the daemon.
- `foundry` is the public apphost; `foundrylocald` is private and is discovered beside it.
- Keep both apphosts Native AOT-compatible. Use explicit DI registration, `LibraryImport` for P/Invoke, and source-generated JSON for IPC and command payloads.
- Run filtered tests from `cli/` (for example, `dotnet test foundry-local-cli.sln --filter Category=Unit`). Build output belongs under `cli/artifacts/`; test reports belong in `cli/TestResults/`.
- The default build uses pinned packages. SDK CI passes `FoundryLocalNativeBinDir` to build against the in-tree C# SDK and load the native artifact from the same run.
