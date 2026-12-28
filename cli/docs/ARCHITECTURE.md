# Architecture

Foundry Local CLI is a Native AOT .NET 10 command-line application that manages local model discovery, download, lifecycle, chat, transcription, diagnostics, and daemon control.

## Solution layout

```
src\
├─ Foundry.Cli\          # Public foundry executable, command tree, rendering, prompts
├─ Foundry.Core\         # Shared contracts, DTOs, config, platform abstractions, output abstractions
├─ Foundry.Daemon\       # Private foundrylocald executable, SDK host, IPC server, lifecycle state machine
└─ Foundry.DaemonClient\ # CLI-side daemon gateway and IPC-backed service implementations

tests\
├─ Foundry.Cli.Tests\
├─ Foundry.Core.Tests\
├─ Foundry.Daemon.Tests\
├─ Foundry.DaemonClient.Tests\
└─ Foundry.Integration.Tests\
```

`foundry` is the supported public binary. `foundrylocald` is a private implementation file shipped beside the CLI and spawned by the daemon client layer.

## Dependency flow

```
Foundry.Cli ─────────────► Foundry.DaemonClient ──► Foundry.Core
     │                                                    ▲
     │                                                    │
     └──────────────────────── uses contracts ────────────┘

Foundry.Daemon ───────────────────────────────────────► Foundry.Core
```

Rules:

- `Foundry.Core` does not reference CLI, daemon, daemon-client, Spectre.Console, Markdig, or SDK UI concerns.
- `Foundry.Cli` does not reference `Foundry.Daemon` directly.
- SDK types do not cross service interfaces; code maps them to DTOs in `Foundry.Core.Sdk.Dtos`.
- UI-dependent implementations stay in `Foundry.Cli`; daemon and SDK host implementations stay in `Foundry.Daemon`.

## Project responsibilities

### Foundry.Cli

- Builds the `System.CommandLine` tree in `Program.BuildRootCommand()`.
- Owns command handlers for model, cache, config, chat, completion, embed, index, run, transcribe, server, status, and report.
- Owns Spectre.Console rendering, markdown rendering, progress bars, prompts, and slash-command UX.
- Selects text or JSON renderer once per invocation from the global `--output` option.
- Centralizes parser and exception handling through `ErrorClassifier` and `IOutputRenderer`.

### Foundry.Core

- Defines service interfaces such as `IModelCatalogService`, `IChatService`, `IEmbeddingService`, `IAudioService`, `IServerService`, and configuration interfaces.
- Defines SDK-facing DTOs, IPC message contracts, config models, output abstractions, and platform abstractions.
- Implements cross-platform helpers that have no CLI UI dependency, including config resolution and platform services.
- Defines Native AOT-safe JSON source-generation contexts.
- Implements `LocalIndexService`: CLI-local source scanning, UTF-8-byte-bounded
  passage chunking, content-hash updates, atomic JSON persistence, and exact
  cosine retrieval. It depends on existing model/embedding service interfaces;
  no SDK types, new daemon operation, or vector-database dependency is introduced.
  Stored indexes retain source text, exact variant identity, dimensions, and
  document/query prefixes, chunk size/overlap, and include/exclude globs.
  Explicit rebuilds replace settings atomically; dry-run previews require no
  model services. Create/rebuild reuse Core's embedding provider resolver and
  persist the selected exact variant, not a runtime/provider override.
  Bounded cross-file embedding batches preserve order, while
  exact retrieval uses validated norms and a top-k priority queue. New storage
  writes use a distinct format so older readers reject unknown settings; legacy
  collections remain readable with their original defaults.
  Git working-tree scans invoke Git for ignore rules.

### Foundry.DaemonClient

- Starts or connects to the private daemon.
- Implements CLI-facing services over IPC.
- Handles daemon discovery, spawn locking, connection retries, protocol negotiation, and daemon startup progress.
- Keeps daemon startup lazy: resolving services does not start the daemon; SDK-backed operations do.

### Foundry.Daemon

- Hosts the Foundry Local SDK and SDK web service.
- Runs the IPC server and operation dispatcher.
- Owns daemon lifecycle state: `bootstrap`, `initializing`, `ready`, `stopping`, `failed`.
- Writes daemon discovery and logs.
- Enforces the IPC operation state matrix before dispatching handlers.

Lifecycle handlers resolve canonical operation-target model IDs without
fetching cache membership or building display metadata. The daemon catalog
implements this fast path; the shared interface retains a default fallback
through `GetAsync` for existing implementations.

Embedding requests use `IpcEmbeddingService` and the unary `embedding.generate`
operation. The daemon's `EmbeddingService` fences requests by canonical model ID;
`SdkEmbeddingBackend` owns a short-lived typed `EmbeddingsSession` and copies
tensor vectors into Core DTOs. `ModelOperationRegistry` is shared by the audio
and embedding implementations, with independent registry instances; model
unload and daemon shutdown drain both before releasing models.

Ranking and typed-decision requests use the Core-only `IPredictiveService`
contract and the unary `predictive.support`, `ranking.rank`, and
`decision.decide` IPC operations. `predictive.support` lets a new CLI detect
and explain an older same-protocol daemon before relying on its model-type
classification. `IpcPredictiveService` contains no SDK types and validates
requests and returned Core DTOs at the client boundary. In the daemon,
`PredictiveService` authoritatively validates the Core contract and
`SdkPredictiveBackend` resolves the canonical model, enforces `Ranking` or
`Decision`, loads it if necessary, and owns a short-lived SDK 2.5.0
`RankingSession` or `DecisionSession`. Those typed sessions use Foundry-owned
DTOs and the SDK's dedicated non-generative source-generated JSON context; the
legacy Betalgo/OpenAI context is not rooted. The backend passes cancellation
through and maps validated SDK results into AOT-safe Core DTOs.
`PredictiveService` uses its own
`ModelOperationRegistry`; unload and shutdown stop admission and drain active
ranking/decision calls before model release. Arbitrary request values cross
the boundary only as `JsonElement`.

Embedding input-format parsing is CLI-owned: text preserves whole documents;
JSONL reads bounded chunks, validates all nonblank JSON string records before
catalog access, and uses the string entry in `EmbedCommandJsonContext` for
AOT-safe deserialization. Core's `EmbeddingNormalization.ApplyL2` uses
double-precision norms and copies vectors, leaving raw backend results intact.
Zero norms fail only when normalization is requested.
Core's reusable `EmbeddingModelResolution.ResolveAsync` returns
`EmbeddingModelSelection(ModelDetail Model, string? ExecutionProvider)`.
It resolves without prompts or lifecycle calls, obtains descriptors from typed
catalog variant rows, and preserves their spelling. Provider requests select a
unique embedding variant in the same alias/source; non-alias requests remain
pinned to their canonical ID. Selected details are revalidated before load.
The CLI retains its existing resolver when no provider is requested.
These options require no SDK types in Core, production reflection, new IPC
operation, or runtime-provider override. SDK 2.5.0's typed embedding API offers
no pooling or requested-dimension controls; untyped passthrough keys are not used.

**Dual transport for chat inference:**

The daemon owns two inference paths for chat and multimodal models:

1. **FFI chat-completions** — used by `chat.complete` IPC op for text-only chat turns. The daemon calls the SDK's FFI-exposed chat API directly in-process.
2. **HTTP Responses API** — used by `responses.complete` IPC op for multimodal (vision) turns carrying image inputs. The daemon POSTs to `{loopback web URL}/v1/responses` using a daemon-lifetime `HttpClient` (constructed in `DefaultDaemonLifecycle`, `SocketsHttpHandler` with no proxy, `Timeout = Infinite`). The HTTP call relies on per-request `CancellationToken` for cancellation.

The CLI-side services (`IpcChatService`, `IpcResponsesService`) select the appropriate transport. Once a chat session sends an image, every subsequent turn—including text-only follow-ups—routes through the Responses API (chained via `previous_response_id`) so the model retains image context.

Audio callbacks are normalized into `TranscriptionEvent` DTOs at the daemon
SDK boundary. Segment identity and source order allow cumulative interim
hypotheses to be replaced and repeated final callbacks to be ignored; a
nonblank terminal aggregate, when present, replaces the collected transcript.
Identities are sequence-based and remain stable when optional timing first
appears on a revision or final callback, or disappears on a later update.
`UtteranceStart` describes the first segment of an utterance, not a one-shot
callback: repeated flags on that segment's revisions and final retain its
identity. A flagged callback after a non-first segment starts a new utterance.
When SDK callbacks omit start times, a final callback closes the current
segment and the next callback receives a new identity even without
`UtteranceStart`. Untimed identical finals are preserved because they cannot
be distinguished from repeated speech without a segment boundary identifier.
File and live streams concatenate all nonblank terminal speech result items
in source order into that aggregate. For older daemons without segment identity
or sequence metadata, consumers deduplicate final callbacks by exact offset,
duration, and text when a start offset is available, preserving repeated speech
at different offsets. Duration-only events are preserved because duration does
not identify a segment's position in the audio.
Both CLI rendering and file transcript collection use the shared event
accumulator for these DTOs, including legacy events. Text-prefix and delta
heuristics are confined to the string-only renderer compatibility API.
The accumulator caches materialized text, maintains unfinished-segment counts,
and incrementally updates the current tail once text has been requested.
Earlier insertions or corrections rebuild in source order; unchanged finals
and duplicate callbacks do not invalidate the text cache. File collection
does not materialize segment text when a terminal aggregate supplies it.
The CLI materializes debounced transcript updates only when painting or
flushing on stop, rather than on every callback.
Ordered updates reuse the current segment state and last identity lookup;
earlier callbacks retain the ordered-map fallback. The renderer retains the
last painted snapshot directly and skips unchanged repaints, without skipping
restoration when an indicator has replaced the transcript.

**Shared spawn-aware-connect helper:**

`DaemonReadyConnector` is a shared helper extracted so `IpcResponsesService`, `IpcChatService`, `IpcModelCatalogService`, and `IpcAudioService` all use the same spawn-aware-connect + `EnsureReady` + spawn-progress flow. This replaced per-service duplication of daemon startup coordination.

## Command handler pattern

Each command is built as a `System.CommandLine.Command` and wires a `SetAction` handler. Handlers resolve services from a per-invocation `ServiceProvider` created with the parsed output mode.

```csharp
var command = new Command("status", "Show daemon state, URLs, PID, uptime, and log location");
command.SetAction((parseResult, cancellationToken) => RunStatusAsync(parseResult, serviceFactory, cancellationToken));
```

This pattern keeps command construction side-effect free. Help and version paths build the command tree but do not start the daemon.

## DI composition

`Program.ConfigureServices(OutputMode)` explicitly registers every service. There is no assembly scanning, reflection-based activation, or convention registration.

Important registrations:

- `IOutputRenderer`: `TextRenderer` or `JsonRenderer`.
- `IPromptService`: `SpectrePromptService`.
- `IPlatformService`: selected by `PlatformServiceFactory`.
- `INoiseSuppressor`: selected by `NoiseSuppressorFactory`.
- `IMicrophoneCapture`: selected by `MicrophoneCaptureFactory`.
- Daemon client services through `AddFoundryDaemonClient()`.
- Progress reporters only in text mode, so JSON output stays clean.
- `IConfigService`, `IConfigResolver`, and `IVersionService`.

## Daemon lifecycle

The CLI starts the daemon on demand through `Foundry.DaemonClient`. The daemon transitions through:

```
bootstrap -> initializing -> ready -> stopping
                         \-> failed
```

Lifecycle operations such as status and log tailing can run before the SDK is ready. SDK-backed operations such as model list, download, load, chat, and audio require `ready`.

The daemon persists by default. Idle shutdown is opt-in with `foundry server start --idle-timeout <minutes>` or the `idle-timeout-minutes` config key.
Graceful shutdown stops IPC admission, drains sessions, unloads models, stops
the SDK web service, and disposes the process-wide SDK manager before deleting
discovery. On Windows, the daemon singleton remains held through that teardown.
If cancellable unloading fails, shutdown still waits for session draining without
cancellation before disposing the SDK manager; a failed drain skips that disposal.
The CLI reports `server stop` success only after the discovered daemon process
is no longer OS-enumerable. When a daemon receives shutdown, IPC and discovery
must also disappear, so stale discovery cannot bypass waiting for a replacement.
Shutdown logs record both entry and completion for
each teardown step, followed by a marker before remaining managed hosts dispose,
so a native or outer-disposal stall can be localized without claiming success.

## IPC protocol

CLI and daemon exchange NDJSON messages with a shared protocol version. `ProtocolVersion.Current` is currently `3`.

Message variants:

- handshake
- request
- response
- progress
- stream_event
- error

See [DAEMON-PROTOCOL.md](DAEMON-PROTOCOL.md) for the internal protocol reference.

## Configuration precedence

Effective settings are resolved in this order:

1. CLI option overrides
2. `FOUNDRYLOCAL_*` environment variables
3. Persisted user configuration
4. Built-in defaults

Supported keys are `port`, `cache-directory`, and `idle-timeout-minutes`.

## Output rendering

`IOutputRenderer` is the renderer-neutral contract.

- `TextRenderer` uses Spectre.Console tables and status lines.
- `JsonRenderer` writes compact one-object-per-line JSON with source-generated serializers.
- Table cells carry semantic `CellStyle`; renderers decide how to display it.
- User-provided text embedded in Spectre markup must be escaped with `Markup.Escape()`.

## Native AOT constraints

The solution is AOT-oriented and treats IL trimming/AOT warnings as errors.

- Use `LibraryImport` instead of `DllImport`.
- Use source-generated JSON contexts for serialized DTOs.
- Avoid reflection-heavy patterns and auto-scanning.
- Register services explicitly.
- Keep package versions in `Directory.Packages.props`.

## Testing

Primary validation:

```bash
dotnet build foundry-local-cli.sln
dotnet test foundry-local-cli.sln --filter "Category=Unit"
```

Test categories:

| Category | Scope |
|---|---|
| `Unit` | No external daemon or SDK dependency. |
| `Integration` | Real Foundry Local SDK or daemon behavior. |
| `E2E` | Compiled binary as a subprocess. |

Tests use xUnit assertions, NSubstitute, and Verify snapshots where appropriate.
