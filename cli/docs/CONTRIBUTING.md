# Contributing to Foundry Local CLI

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) specified in [`global.json`](../global.json)
- PowerShell 7.4 or newer to reproduce the checkout-SDK CI tests

## Getting Started

```bash
git clone https://github.com/microsoft/foundry-local.git
cd foundry-local/cli
dotnet build
dotnet test foundry-local-cli.sln --filter "Category=Unit"
```

## Building

```bash
# Debug build (solution)
dotnet build foundry-local-cli.sln

# Release AOT publish — must target a specific project; the solution-level
# publish skips AOT because Test/Tests projects aren't AOT-compatible.
dotnet publish src/Foundry.Cli/Foundry.Cli.csproj      -c Release -r <rid>
dotnet publish src/Foundry.Daemon/Foundry.Daemon.csproj -c Release -r <rid>
```

Supported `<rid>` values: `win-x64`, `win-arm64`, `osx-arm64`, `linux-x64`, `linux-arm64`.

Notes:

- **Use `build.py` for full distributions.** `python build.py --rid <rid>` runs the per-project AOT publish, merges the CLI + daemon trees, strips debug/import files, and (with `--package`) invokes the platform packager.
- **Unified SDK packages.** SDK 2.5.0 uses `Microsoft.AI.Foundry.Local` plus `Microsoft.AI.Foundry.Local.Runtime` for every platform, with ONNX Runtime 1.32.0 and ONNX Runtime GenAI 0.20.0. The runtime package bundles Windows AI Machine Learning 2.4.89 for Windows.
- **Cross-compiling from Windows.** `build.py` explicitly uses `net10.0` for non-Windows targets, matching the CI matrix.
- **`linux-arm64` cross-compile** additionally needs the GNU cross toolchain (`binutils-aarch64-linux-gnu`, `gcc-aarch64-linux-gnu`, `g++-aarch64-linux-gnu`, `zlib1g-dev`) and `-p:ObjCopyName=aarch64-linux-gnu-objcopy`.

The AOT publish step validates that all code is AOT-compatible. If you see IL2xxx or IL3xxx warnings, they are treated as errors and must be fixed before merging (a small number of package-level warnings from Spectre.Console are explicitly allowed in the CLI `.csproj`).

The daemon uses the SDK's typed `ChatSession`/`AudioSession`/`EmbeddingsSession`, `Request`/`RequestOptions`,
and speech result APIs rather than the obsolete OpenAI client factories. Existing
vision and Responses requests continue to use the SDK's loopback HTTP service.
`foundry embed` exposes single-text and batch embeddings through the typed SDK
and unary daemon IPC, including file/stdin input. SDK 2.5.0 also supports BYOM
registration, custom tools, and chat request preflight; exposing those additional
capabilities is separate from the dependency upgrade.

`foundry index create/search/update/rebuild` orchestrates the existing model and
embedding interfaces in Core's `LocalIndexService`. Keep index persistence,
chunking, and retrieval SDK/UI-free, register services explicitly, and use
source-generated JSON for both storage and command responses. Focused tests
cover persisted search, Unicode/source locations, incremental updates, pruning,
invalid vectors, cancellation, and preservation of the previous index on failure.
No daemon protocol changes are needed for this workflow.
Persist chunking and source-filter settings; replace them only through explicit
rebuilds. Keep inference batches bounded by count and bytes, preserve positional
vector mapping, and compare exact-search rankings against exhaustive cosine
results when changing top-k selection. Dry-run previews must not call model
services or mutate collection files. Legacy storage reads retain original
defaults, and new storage formats must not be silently accepted by older CLIs.

Embedding options preserve whole-document text/raw defaults. JSONL is CLI-side
bounded, cancellable decoding through the source-generated string serializer;
all malformed/non-string/decoded-blank records fail before catalog operations.
Limits are 4,194,304 encoded UTF-16 document characters including separators,
1,048,576 per physical record excluding its separator, and 4,096 string records.
L2 normalization is Core postprocessing using double-precision norms and copied
float arrays; zero norms fail without partial success.
`EmbeddingModelResolution.ResolveAsync(IModelCatalogService, string, string?,
CancellationToken)` is a reusable, non-interactive Core resolver returning the
selected `ModelDetail` and the original discovered provider descriptor.
Provider selection filters existing typed catalog rows, pins non-alias lookups,
rejects ambiguous/incompatible/non-embedding targets, and re-resolves the exact
selected ID. It adds no service member, SDK type leak, daemon op, or runtime override.

Cached SDK 2.5.0 evidence: `lib/net9.0/Microsoft.AI.Foundry.Local.xml`,
`EmbeddingsSession(IModel)` (lines 877–892) requires a loaded embedding model;
`IModel.Variants` / `SelectVariant(IModel)` (1226–1238) allow only existing
variants, which may also be used directly. Inspection of the corresponding DLL
shows `RequestOptions` exposes `Search`, `ToolChoice`, and `AdditionalOptions`,
with no typed pooling or requested-dimension properties. XML lines 1854–1873
describe the latter as untyped passthrough, not a guarantee of supported keys.
Do not invent embedding pooling/dimension flags or pass speculative dictionary
keys. Mock catalog/embedding service interfaces, not SDK objects, for option
tests. Keep parser regressions: unknown flags can otherwise become positional
text, giving false-positive source-validation failures.

## Running Tests

```bash
# All tests
dotnet test foundry-local-cli.sln

# By category
dotnet test foundry-local-cli.sln --filter "Category=Unit"          # No external dependencies
dotnet test foundry-local-cli.sln --filter "Category=Integration"   # Requires Foundry Local SDK
dotnet test foundry-local-cli.sln --filter "Category=E2E"           # Requires built binary
```

### Test Categories

| Category | What it tests | Requirements |
|----------|--------------|-------------|
| **Unit** | Individual classes and methods in isolation | None — runs on any machine |
| **Integration** | Services interacting with the Foundry Local SDK/daemon | Foundry Local installed and running |
| **E2E** | The compiled `foundry` binary as a subprocess | `dotnet publish` output available |

### Responses Runtime Smoke

Set `FOUNDRYLOCAL_INTEGRATION_RESPONSES_MODEL` to an exact, already-cached
text-generation model ID, then run the integration-category
`ResponsesRuntimeIntegrationTests`. The smoke starts an ephemeral local web
service, checks output limits of 1 and 8 tokens against the bundled native
runtime, and replays its actual SSE into the daemon parser. It never downloads
models. For CUDA, set `FOUNDRY_LOCAL_CUDA_EP_LIBRARY` to a cached provider library
matching the pinned ORT/GenAI versions; add its directory to the process's native
library search path. The native override registers that library without an EP
download. Run GPU integration tests only when the device is available.

### Embedding Runtime Smoke

Set `FOUNDRYLOCAL_INTEGRATION_EMBEDDING_MODEL` to an exact, already-cached
embedding variant ID and run `EmbeddingRuntimeIntegrationTests` in
`Foundry.Daemon.Tests`. Without the variable the test is skipped. It checks
single and batch vector dimensions, finite values, input order against
single-input results, and token usage, then cancels an active native batch
and drains its operation before model unload. It never downloads models.
SDK 2.5.0 may report zero embedding token usage; the CLI preserves SDK counters
without estimating them. Batch members use separate native requests because
this SDK does not interrupt an embedding batch on cancellation; draining waits
for at most the current input's forward pass, not the remaining batch.
For CUDA, use the cached-provider override described above and run only when
the device is available.

### Platform-Specific Testing Notes

- **Windows:** Full test suite. Use the `win-x64` or `win-arm64` runtime identifier.
- **macOS:** Use `osx-arm64` (Apple Silicon). Some GPU tests may require Metal support.
- **Linux:** Use `linux-x64` or `linux-arm64`. GPU tests require appropriate drivers; `linux-arm64` cross-compile from x64 requires the GNU `aarch64` toolchain.
- **CI:** [SDK CI](../../.github/workflows/ci.yml) runs CLI unit and model-free E2E tests on the same five runners as the SDK. It builds against the checkout's C# SDK and uses the matching native runtime artifact from that run. Model-dependent suites are opt-in. The workflow does not build or sign packages.

To reproduce the CI tests with an extracted native artifact, from `cli/` run:

```powershell
pwsh -File tests/test-checkout-sdk.ps1 -Rid <host-rid> -NativeDir <absolute-native-directory>
```

The script expects clean CLI build outputs. Normal `dotnet build` uses the pinned
NuGet dependencies instead.

## TDD Workflow

We follow strict Test-Driven Development. Every PR must include tests alongside implementation.

### The Red-Green-Refactor Cycle

1. **Red** — Write a test for the new behavior. Run it and confirm it fails.
2. **Green** — Write the minimum code to make the test pass.
3. **Refactor** — Clean up the implementation while keeping all tests green.
4. **Commit** — PR includes both tests and implementation.

### Example

```csharp
// 1. Write the test first
[Fact]
[Trait("Category", "Unit")]
public async Task ListAsync_ReturnsModels_WhenCatalogHasEntries()
{
    // Arrange
    var catalog = Substitute.For<IModelCatalogService>();
    catalog.ListAsync(Arg.Any<CancellationToken>())
        .Returns(new[]
        {
            new ModelListItem
            {
                Alias = "phi-4-mini",
                Id = "phi-4-mini",
                DisplayName = "Phi 4 Mini",
                Type = ModelType.Chat,
                Device = DeviceKind.Cpu,
            },
        });

    // Act
    var models = await catalog.ListAsync();

    // Assert
    var model = Assert.Single(models);
    Assert.Equal("phi-4-mini", model.Alias);
}

// 2. Run the test — it should fail (red)
// 3. Implement the service method
// 4. Run the test — it should pass (green)
// 5. Refactor if needed
```

## Branch Naming

```
username/feature-name
```

Examples: `jdoe/model-download`, `asmith/chat-streaming`

## Commit Conventions

- Use descriptive messages in present tense
- Keep commits focused on a single logical change
- Example: `Add model list command with table rendering`

## Pull Request Process

1. Create a feature branch from `main`: `git checkout -b username/feature-name`
2. Write tests first (TDD)
3. Implement the feature
4. Verify all tests pass: `dotnet test foundry-local-cli.sln`
5. Verify AOT build succeeds for the relevant RID: `dotnet publish -c Release -r win-x64`
6. Push and open a PR
7. Ensure CI passes
8. Request review

## Code Style

This project uses an `.editorconfig` for consistent formatting:

- File-scoped namespaces
- LF line endings
- 4-space indentation (2-space for XML/JSON/YAML)
- Private fields: `_camelCase`
- Interfaces: `IServiceName`

## Adding Dependencies

All package versions are centrally managed. To add a new dependency:

1. Add the version to `Directory.Packages.props`:
   ```xml
   <PackageVersion Include="NewPackage" Version="1.0.0" />
   ```
2. Reference it in the project `.csproj` without a version:
   ```xml
   <PackageReference Include="NewPackage" />
   ```
3. Verify AOT compatibility by running `dotnet publish -c Release`

## Key Conventions

- **AOT safety:** No reflection-based patterns, no assembly scanning, use `LibraryImport` for P/Invoke
- **Service interfaces:** Define in `Foundry.Core`, never expose SDK types through them
- **DI:** Register explicitly in `Program.ConfigureServices()` — no auto-discovery
- **Async:** Always include `CancellationToken cancellationToken = default`
- **User input in markup:** Always call `Markup.Escape()` before embedding in Spectre.Console markup strings
- **Mocking:** Use NSubstitute (not Moq) for better AOT compatibility
- **Analyzers:** The repo enables `Microsoft.CodeAnalysis.NetAnalyzers` at `Recommended` level with `CodeAnalysisTreatWarningsAsErrors=true`. Build must stay warning-clean.
- **Public API surface:** Default to `internal` in `Foundry.Core` and `Foundry.DaemonClient`; reach for `public` only when a cross-project consumer or source-gen attribute genuinely requires it. (Neither library ships as a standalone NuGet package, so any new `public` member is reviewed against that constraint.)

## Contributor Checklists

### Adding a `foundry` subcommand

1. Define command construction in a `*CommandTree.cs` under `src/Foundry.Cli/Commands/<area>/`.
2. Wire the action through a `RunXAsync` static helper that resolves services from the per-invocation DI container.
3. Add a `JsonSerializable`-attributed response DTO and register it in the area's `*CommandsJsonContext`.
4. Update `docs/CLI-REFERENCE.md` and (if scriptable) `docs/JSON-API-REFERENCE.md`.
5. Add a unit test for the handler (mocking the resolved services with NSubstitute) and a snapshot/parity test where applicable.
6. If the command resolves a model, route through the existing fuzzy resolver helper rather than calling `IModelCatalogService` directly.

### Adding a daemon IPC op

1. Add the op id to `Foundry.Core.Daemon.Ipc.IpcOps` with the canonical `<namespace>.<verb>` name.
2. Mirror the constant in `Foundry.Daemon.Ipc.IpcOpRegistry` and add its `OpDescriptor` row to `BuildOpTable` (decide on lifecycle vs SDK family and admit states).
3. Add typed args/response contracts under `Foundry.Core.Daemon.Ipc.Contracts` and register them in `IpcDtosJsonContext` (CLI side) and `SdkHandlersJsonContext` (daemon side).
4. Wire the handler in `Foundry.Daemon.Sdk.SdkHandlerRegistration.RegisterAll` — use `RegisterRequestWithArgs` / `RegisterCommand` / `RegisterRequest` helpers for the standard cases. The `All_Sdk_ops_have_a_registered_handler` test will fail if a handler is missing.
5. On the CLI side, add a method to the corresponding `Foundry.DaemonClient.Sdk.Ipc*Service` and expose it via the matching `Foundry.Core.Sdk.I*Service` interface.
6. Document the op in `docs/DAEMON-PROTOCOL.md`.

### Adding a new `public` type or member

1. Default to `internal`. If tests need access, add `InternalsVisibleTo` to the owning project.
2. Only mark `public` if it must be visible across project boundaries beyond what `InternalsVisibleTo` covers (typically: a DI-facing interface, a source-gen `JsonSerializerContext`, or a consumer-tunable options class).
3. Add an XML `/// <summary>` to every public member.

### Adding platform-specific code

1. Put OS-specific implementations behind an interface in `Foundry.Core.Platform/` and route selection through `PlatformServiceFactory` (or sibling factories like `NoiseSuppressorFactory`, `MicrophoneCaptureFactory`).
2. P/Invoke must use `[LibraryImport]` and the calling chain must be annotated with `[SupportedOSPlatform("windows")]` (or equivalent) so the AOT analyzer can verify reachability.
3. Keep the factory selection deterministic at composition time — no runtime DI conditionals.
