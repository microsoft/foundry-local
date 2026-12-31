# Daemon IPC Protocol

> Internal protocol. This document is for debugging and contributor reference. The IPC protocol is not a public integration contract and may change between releases.

The public integration surface is the `foundry` CLI and the SDK-hosted local HTTP service discovered through `foundry server status`. Do not invoke `foundrylocald` or speak IPC directly from external tools.

## Transport and framing

The CLI talks to the daemon over a local IPC transport. On Windows, both ends
of the named pipe require the same user; run the CLI and daemon at the same
elevation level. Messages are newline-delimited JSON (NDJSON): one UTF-8 JSON
object followed by `\n`.

The reader scans each received byte once, including fragmented large image
requests. Small outbound frames combine the payload and newline into one
transport write; large frames avoid an additional payload-sized copy. These
optimizations do not change the wire format.

Each connection dispatches one request at a time and reads ahead while a handler
runs. Request pipelining is not supported: another frame before a terminal
response starts closes that connection and cancels its active handler.
Clients must wait for the terminal response before sending another request.
Separate connections dispatch concurrently; multiple CLI instances are unaffected.
Client cancellation closes the transport; EOF or a transport read failure cancels
the active handler's token, including unary embedding inference, so its
model-operation registration can drain before unload or shutdown.
With SDK 2.5.0, embedding cancellation waits for the current input's native
forward pass; remaining batch inputs are not submitted. Native sessions are
disposed before releasing the model-operation registration.

Every message uses the shared `IpcMessage` envelope fields plus a message-specific payload:

| Field | Description |
|---|---|
| `kind` | Discriminator: `handshake`, `request`, `response`, `progress`, `stream_event`, or `error`. |
| `correlation_id` | Client-generated id echoed on every response, progress event, stream event, or error for the request. |

## Handshake

The daemon closes the connection if the handshake does not complete within five seconds.

Both sides exchange:

```json
{"kind":"handshake","correlation_id":"...","role":"client","protocol_version":3,"app_version":"1.0.0"}
```

`role` is `client` for CLI requests and `server` for daemon replies. `protocol_version` is the compatibility gate. The current protocol version is `3`. Protocol 3 requires support for the `model.register` capability metadata fields `supports_tool_calling` and `supports_reasoning`; older daemons could silently ignore them. Application version mismatch is informational; protocol mismatch closes the connection and surfaces a daemon protocol error to the CLI with guidance to stop the old daemon. `foundry server stop` may reconnect using known older protocols 1 or 2 solely to dispatch `daemon.shutdown`; no other operation uses that compatibility path. During `server restart`, shutdown polling tolerates those known mismatches until the old daemon exits, within the normal shutdown timeout. Unknown protocol mismatches still fail.

## Message shapes

### Request

```json
{"kind":"request","correlation_id":"...","op_id":"model.info","args":{"alias_or_id":"phi-4-mini"}}
```

`op_id` is one of the registered operation ids. `args` is an op-specific object. Empty-argument ops use `{}` or `null`.

### Response

```json
{"kind":"response","correlation_id":"...","op_id":"model.info","result":{"alias":"phi-4-mini"}}
```

Exactly one terminal `response` or `error` is emitted for each request.

### Progress

```json
{"kind":"progress","correlation_id":"...","op_id":"model.download","stage":"downloading","percent":42.5,"message":"Downloading model","payload":{}}
```

Progress messages are emitted before the terminal response for long-running operations such as downloads and startup execution-provider setup. `percent` is `0..100` when determinate.

### Stream event

```json
{"kind":"stream_event","correlation_id":"...","op_id":"chat.complete","event_type":"token","payload":{"contentDelta":"hello"}}
```

Stream events carry append-only payloads such as chat tokens, transcription fragments, startup events, or log lines.

### Error

```json
{"kind":"error","correlation_id":"...","op_id":"catalog.list","error_kind":"daemon_not_ready","message":"Daemon is initializing; op 'catalog.list' will be accepted once Ready.","payload":{"state":"initializing"}}
```

Error kinds:

Classified handler errors may include an optional `payload.hint` string with recovery guidance. Clients preserve that hint in the CLI error output. Older daemons without a hint, or malformed/non-string hints, retain the client's default guidance. This is an additive payload field, not a protocol-version change.

| Kind | Meaning |
|---|---|
| `daemon_not_ready` | The daemon is in `bootstrap` or `initializing` and the op requires `ready`. |
| `daemon_shutting_down` | The daemon is stopping and rejects new work. |
| `daemon_startup_failed` | Startup failed; the daemon replays the recorded diagnostic. |
| `unknown_op` | The op id is not registered or no handler is bound. |
| `op_handler_failed` | Unclassified handler failure; report guidance, not restart guidance. |
| `invalid_args` | The request payload could not be deserialized for the op. |
| `invalid_argument` | Classified caller input or SDK usage error; exit 2. Distinct from payload deserialization failure. |
| `unknown_command` | Unknown CLI command; exit 2. |
| `model_not_found` | The requested model was not found; exit 3. |
| `server_error` | Evidence-backed daemon or local web-service health failure; exit 4 with restart guidance. |
| `network_error` / `ssl_error` | Network or TLS failure; exit 5. |
| `permission_error` / `file_io_error` | Permission or file access failure; exit 6. |
| `out_of_memory` | Insufficient memory; exit 1. |
| `generation_limit` | Output-token limit reached without visible assistant output; exit 7. |
| `operation_cancelled` | Operation cancelled; exit 130. |
| `internal_error` | Classified handler/runtime failure without daemon-health evidence; exit 1 with report guidance. |

Managed SDK streaming wrappers retain the underlying coded exception's category
and diagnostic. Errors are classified by their typed code or wire discriminator,
never by diagnostic message text. Same-protocol older daemons that report
`op_handler_failed` retain the generic handler-failure category and report guidance.
For legacy `chat.complete` and `responses.complete` handler failures, the CLI also
offers conditional context-reduction guidance. Broad, case-insensitive diagnostic
matches (input/prompt/context together with exceed/too-long/overflow wording) can
make that advice more specific, but it remains tentative: the original diagnostic,
server-error category, and exit 4 are preserved. Other operations and typed errors
are unchanged; only `generation_limit` recommends increasing `--max-tokens`.

## Daemon states

| State | Meaning |
|---|---|
| `bootstrap` | Process started and is preparing lifecycle services. |
| `initializing` | SDK and service startup are in progress. |
| `ready` | SDK-backed operations and the local HTTP service are available. |
| `stopping` | Shutdown is in progress. |
| `failed` | Startup failed and the daemon will surface the diagnostic. |

An SDK execution-provider registration result with `Success: false` permits startup to continue only when the combined failed and still-unregistered names are non-empty, contain no blank names, and every name exactly matches a requested provider. This applies to any requested execution provider, not only specific providers. The daemon logs the SDK status and unavailable providers as a warning and continues with any providers still available. Unknown or unrequested provider names, unattributed global failures, and a reported success with requested providers still missing remain fatal. Cancellation and thrown SDK exceptions do not use this fallback; native process crashes are not recovered.

## Operation state matrix

| Operation family | Bootstrap | Initializing | Ready | Stopping | Failed |
|---|---:|---:|---:|---:|---:|
| `daemon.status` | Yes | Yes | Yes | Yes | Yes |
| `daemon.shutdown` | Yes | Yes | Yes | Yes | No |
| `daemon.startup.subscribe` | Yes | Yes | Yes | No | Yes |
| `daemon.web-urls` | No | No | Yes | No | No |
| `server.logs.tail` | Yes | Yes | Yes | Yes | Yes |
| SDK-backed catalog/model/chat/audio/cache ops | No | No | Yes | No | No |

Rejected requests are returned as `error` messages, not silently dropped.

## Operation ids

Lifecycle and diagnostics:

| Op id | Summary |
|---|---|
| `daemon.status` | Return daemon lifecycle state and failure diagnostic. |
| `daemon.shutdown` | Request graceful shutdown. |

The empty `daemon.shutdown` response acknowledges the request; it does not by
itself prove that native teardown or process exit has completed. `foundry
server stop` captures the daemon identity from discovery before dispatching the
operation and waits for that exact process to disappear. A process that remains
OS-enumerable, including a termination-pending process, is reported as
incomplete cleanup rather than success. When a daemon receives shutdown, stop also
waits for IPC and discovery to disappear: discovery can still identify a dead
predecessor while a replacement daemon accepts the shutdown request. Session
draining must complete without cancellation before SDK manager disposal, even
when model unloading was cancelled; a failed drain skips manager disposal.
The shutdown log records start and completion boundaries for each teardown step;
absence of a completion marker
identifies the active managed boundary without proving the underlying native
wait's root cause.
| `daemon.startup.subscribe` | Stream startup heartbeats, execution-provider progress, and state changes. |
| `daemon.web-urls` | Return SDK web service URLs when ready. |
| `server.logs.tail` | Reserved for daemon log streaming. Registered today, but the handler currently returns `op_handler_failed` with `server.logs.tail handler is not yet implemented.` |

Catalog, model, cache, and chat:

| Op id | Args | Result or stream |
|---|---|---|
| `catalog.list` | `CatalogListArgs` | `ModelListItem[]` |
| `catalog.list-variants` | `CatalogListArgs` | `ModelVariantRow[]` |
| `catalog.list-cached` | `CatalogListArgs` | `ModelListItem[]` |
| `catalog.get` | `ModelLookupArgs` | `ModelDetail?` |
| `model.info` | `ModelLookupArgs` | `ModelDetail` |
| `model.list-loaded` | empty | `ModelListItem[]` |
| `model.download` | `ModelDownloadArgs` | progress, then empty response |
| `model.load` | `ModelLookupArgs` | empty response |
| `model.unload` | `ModelLookupArgs` | empty response |
| `model.register` | `ModelRegisterArgs` | `ModelDetail` |
| `model.unregister` | `ModelLookupArgs` | empty response |
| `cache.remove` | `ModelLookupArgs` | empty response |
| `chat.complete` | `ChatCompleteArgs` | `ChatResponse` token events, then terminal `ChatResponse` |
| `chat.close` | `ChatCloseArgs` | empty response; closes the session, optionally awaiting native cleanup |
| `embedding.generate` | `EmbeddingGenerateArgs` | unary `EmbeddingResult` |
| `predictive.support` | empty | empty response; capability probe for ranking and decisions |
| `ranking.rank` | `RankingRankArgs` | unary `RankingResult` |
| `decision.decide` | `DecisionDecideArgs` | unary `DecisionResult` |
| `responses.open` | empty | `{ "owner_id": "..." }` |
| `responses.complete` | `ResponsesCompleteArgs` | `ResponseChunk` stream events, then terminal `ResponseChunk` |
| `responses.close` | `ResponsesCloseArgs` | empty response after best-effort cleanup; must use the owner connection |
| `responses.delete` | `ResponsesDeleteArgs` | empty response; deletes the response and its retained descendants |

`ModelRegisterArgs` contains `model_path`, canonical `model_id`, and `metadata`. Metadata requires `task` and optionally carries `display_name`, `device_type`, `execution_provider`, `context_length`, `supports_tool_calling`, and `supports_reasoning`. The two capability fields are nullable booleans: `true` and `false` set the corresponding SDK integer properties to `1` and `0`; omitted or `null` values leave the properties unset. Registration targets the SDK local catalog and does not copy or own the model assets. Unregistration preserves those assets and fails while the target model is loaded.

`catalog.list-cached` returns cache entries from both Public and Local catalogs, including local registrations returned by the SDK's cached-model query. Public-only bulk cache eviction is CLI filtering, not a restriction on this IPC operation. Model discovery and loaded-model listings also include local registrations. For `responses.complete`, the daemon uses the resolved catalog to select the SDK HTTP route: `/v1/responses` for public models and `/catalogs/local/v1/responses` for local models. Any SDK base-URL path prefix is preserved.

Display paths (`ModelListItem.CachePath`, `ModelVariantRow.CachePath`, and `ModelDetail.ModelPath`) are nullable metadata. A typed SDK `FoundryLocalException` from `GetPathAsync`, except cancellation, is logged as a warning and replaced with a null path. Catalog list/get/info, loaded, cached, and variant results retain their rows, IDs, source, and cache flags despite stale or missing display paths. Download-cache paths in `ModelMapper.ToListItemAsync` and variant paths require cache membership for the selected ID, not just a cached sibling. Local Catalog selected-model list/get uses a separate registered-folder lookup irrespective of cache membership, even when only a sibling is cached. Cancellation, including nested typed SDK cancellation and wrapped inner `OperationCanceledException`, and other exception types propagate. This tolerance does not apply to load, download, or unregister failures.

The CLI normalizes `model_path` to an absolute path relative to its own current working directory before dispatch, and validates the directory and required `genai_config.json`. Registration checks the derived local alias and canonical ID against Public Catalog resolution and rejects conflicts before creating a local registration. Unique local versions and variants may share a local alias. Subsequent model resolution checks both catalogs and rejects ambiguous public/local matches with guidance to unregister and rename the local model.

`embedding.generate` takes `alias_or_id` and a non-empty `input` string array.
The result contains `Model` (canonical variant ID), ordered `Embeddings`
(`float[][]`), `PromptTokens`, and `TotalTokens`. It uses the SDK's typed
`EmbeddingsSession`, not HTTP. Each request owns and disposes its native session,
request, and response; vectors are copied into managed memory before disposal.
The shared model-operation registry fences active requests against unload and
drains them during shutdown. Cancellation cancels the native request.
Malformed inputs and unsupported model tasks fail explicitly. The client rejects
missing terminal results, incomplete batches, and invalid vectors.
This op is additive: an older daemon returns `unknown_op`, which the embedding
client turns into an actionable `foundry server restart` hint. No shared
envelope or protocol-version change is required.

`predictive.support` is a Ready-only capability probe. The CLI calls it before
model resolution so an older daemon returns a restart hint rather than
misclassifying a ranking or decision model.

`ranking.rank` and `decision.decide` carry `alias_or_id` plus the corresponding
Core request DTO. They are Ready-only unary operations. The daemon resolves the
canonical model ID, enforces the catalog task, and invokes SDK 2.5.0's typed
`RankingSession` or `DecisionSession`. The SDK's dedicated non-generative
source-generated JSON context keeps these sessions Native AOT-safe without
rooting the legacy OpenAI compatibility context. The client validates returned
shape and identity when given an exact versioned model ID; the daemon performs
authoritative request and result validation. Cancellation is passed to the SDK.
The shared
operation-registry pattern fences active predictive calls from model unload and
daemon shutdown. An older daemon's `unknown_op` response becomes a
`foundry server restart` upgrade hint.

The CLI's embedding input/normalization/provider options do not change this op,
its arguments, or the protocol version. `--input-format jsonl` performs bounded,
cancellable decoding of one JSON string per nonblank file/stdin record before
catalog access; only validated decoded strings cross IPC. `--normalize l2` is
client-side double-precision postprocessing into new float vectors after result
validation; raw is the default, and zero norms fail without partial output.
`--execution-provider` resolves a unique existing embedding variant through the
typed catalog interface and sends its canonical ID via the existing
`alias_or_id` field. Explicit/bare variant IDs never select siblings. Unknown,
incompatible, non-embedding, and ambiguous matches fail before model lifecycle
operations; there is no provider override or new daemon operation.
SDK 2.5.0 has no typed embedding pooling or requested-dimension controls;
`AdditionalOptions` passthrough is not evidence of native support for either.

Chat sessions are keyed by `session_id`. `chat.complete` accepts optional
`allow_create` (default `true` for compatibility). Clients send `true` only for
the first, history-seeding request and `false` for incremental continuations.
A missing or expired continuation fails explicitly rather than silently losing
history; the client must reset and seed a new session. The daemon admits at most
64 native chat sessions and sweeps once per minute for sessions idle for at least
15 minutes. Active and queued operations do not expire. Explicit close, model
unload, and daemon shutdown also release sessions. Capacity exhaustion is an
error, not eviction of an active session.

`chat.close` accepts optional `wait_for_cleanup` (default `true`). With `false`,
the response acknowledges that the session is marked closing and cannot accept
more turns; the daemon finishes native cleanup in the background. Closing
sessions still count toward capacity until cleanup finishes, and model unload
and daemon shutdown wait for that cleanup. Cleanup failures are logged by the
daemon. CLI session disposal uses this mode so slow native destruction does not
delay returning to the shell; session reset still waits for cleanup. Older
same-protocol daemons may ignore this additive field and continue waiting for
native cleanup, subject to the client's five-second close timeout.

Sessions being created count toward capacity. Native session creation runs
outside the global registry lock, so a cold model load does not block
unrelated models. Close and shutdown wait for pending creation before
disposing its resources; model unload remains fenced against creation.

Download progress is advisory and may coalesce intermediate percentages when
delivery falls behind. Reporting never waits for IPC delivery on the SDK
callback thread. The latest queued update is drained before the completion
response; transport failures cancel the download and surface as errors.

Audio:

| Op id | Args | Result or stream |
|---|---|---|
| `audio.transcribe-file` | `AudioTranscribeFileArgs` | transcript stream events, then empty response |
| `audio.live.open` | `AudioLiveOpenArgs` | `{ "session_id": "..." }` |
| `audio.live.append` | `AudioLiveAppendArgs` | empty response |
| `audio.live.stop` | `AudioLiveStopArgs` | empty response |
| `audio.live.events` | `AudioLiveEventsArgs` | live transcript stream events |
| `audio.live.supported` | `AudioLiveSupportedArgs` | `{ "is_supported": true }` |

If delivery of `audio.live.open`'s response fails or is canceled, the daemon
closes the newly opened session using an independent cleanup cancellation token,
stopping and draining it before disposal. Cleanup failures are logged without
replacing the original delivery failure.

The connection that calls `audio.live.open` owns the session. Closing that
connection without stopping aborts and disposes the session. The separate
`audio.live.events` connection does not own it; losing only the event
subscription leaves the live session open.

Canceling `audio.live.stop` aborts the SDK request and drains its output pump
before releasing native session resources. Model unload and daemon shutdown
wait for that cleanup before unloading the model. A disposal failure after a
successful stop is returned as an error, not an empty success response. If both
stop and disposal fail, the stop failure is returned and the disposal failure
is logged.
Disposed sessions are removed from the live-session and operation registries even
when cleanup throws. If the backend cannot confirm that native work drained and
all native resources were released, a separate per-model failure guard rejects
new audio work, model unload, and graceful SDK shutdown with restart guidance.
Confirmed native cleanup does not retain that guard merely because managed
cleanup or the earlier stop failed.

## Generation streaming

Both generation operations send incremental content as stream events and reserve
the final `IpcResponse` for one explicit terminal DTO. Missing, duplicate, or
trailing terminal frames are errors and must not commit usage.

For `chat.complete`, non-terminal `ChatResponse` events carry `ContentDelta`.
The final response carries `IsTerminal: true` plus optional `FinishReason`,
`PromptTokens`, and `CompletionTokens`. `ContentDelta` on that terminal is used
only as the aggregate fallback when no visible streamed text was delivered:

```json
{"kind":"response","correlation_id":"...","op_id":"chat.complete","result":{"ContentDelta":"","FinishReason":"stop","PromptTokens":42,"CompletionTokens":15,"IsTerminal":true}}
```

Unavailable finish or usage metadata remains absent/null on the DTO; consumers
must not replace it with zeroes or estimates.

For protocol-v1 compatibility with the immediately preceding daemon, the client
also recognizes terminal metadata sent as the last stream event when the final
`IpcResponse` is exactly `{}`. The final response frame supplies terminal
provenance; a competing non-empty final payload is rejected as a duplicate.

## Responses API streaming

The `responses.complete` op carries image inputs that the FFI-based
`chat.complete` path cannot. It follows the same one-terminal framing rule and
adds the response id needed for server-side chaining:

**Request contract:** `ResponsesCompleteArgs`

```json
{
  "alias_or_id": "phi-vision-mini",
  "input": [
    {
      "role": "user",
      "content": [
        { "type": "text", "text": "What is in this image?" },
        { "type": "image", "image": "<base64>" }
      ]
    }
  ],
  "previous_response_id": null,
  "options": { "maxTokens": 500, "temperature": 0.7 }
}
```

**Streaming framing:**

1. **Non-terminal deltas** arrive as `IpcStreamEvent` messages carrying a `ResponseChunk` with only `contentDelta` (or `refusal`) populated:

```json
{"kind":"stream_event","correlation_id":"...","op_id":"responses.complete","event_type":"token","payload":{"contentDelta":"Hello"}}
```

2. **Terminal frame** arrives as the final `IpcResponse` whose `result` is a
   `ResponseChunk` with a non-empty `responseId`. For `response.completed`,
   `finishReason` is `stop` (or `refusal` when refusal content is reported);
   for `response.incomplete` with reason `max_output_tokens`/`max_tokens`
   or explicit `incomplete_details: null` and visible
   text, it is `length`. The null detail can indicate context/session exhaustion;
   it does not establish an output-token limit. Usage fields are included when
   reported by the server. To preserve protocol-v1 append semantics,
   `contentDelta` and `refusal` carry only the unstreamed suffix when the
   corresponding aggregate begins with content already sent in delta events.
   This includes whitespace-only prefixes. When no corresponding delta exists,
   the terminal carries the full aggregate as fallback:

```json
{"kind":"response","correlation_id":"...","op_id":"responses.complete","result":{"contentDelta":"","finishReason":"stop","responseId":"resp_abc123","inputTokens":42,"outputTokens":15,"totalTokens":57}}
```

   The terminal and its usage are held until the SSE stream ends. A single
   optional `[DONE]` after the terminal is accepted; failures, duplicate terminals,
   or any other trailing event are rejected before emitting a success frame.
   For a non-prefix mismatch, the daemon removes the longest suffix/prefix
   overlap and otherwise preserves the full terminal aggregate. This avoids
   repeating shared content without hiding unmatched terminal content.

3. **No usable result:** A `max_output_tokens`/`max_tokens` incomplete response with no
   visible output returns `generation_limit` (exit 7, increase `--max-tokens`).
   Explicit null `incomplete_details` with no visible output returns
   `invalid_argument` (exit 2, reduce the prompt/context or start a fresh
   session). Unsupported or missing incomplete reasons return a report-only
   `internal_error` (exit 1); their provider diagnostic stays in the daemon
   logs. Incomplete responses with a missing or empty `response.id` return
   `internal_error` even when no visible output was produced. Missing or
   malformed terminal responses produce an IPC error, not a success-shaped
   frame. HTTP 400 rejections from the Responses endpoint return
   `invalid_argument` (exit 2), preserving the server diagnostic and input
   guidance, including context-reduction guidance for oversized prompts.
   Failure of the local Responses web service itself retains `server_error`
   (exit 4, restart guidance), unlike malformed/model-response failures.

**Bundled runtime:** SDK/Runtime 2.2.1 reports output-token exhaustion as
`response.incomplete` with `incomplete_details.reason: max_output_tokens`.
Context/session exhaustion also reports `response.incomplete`, but with null
details rather than an output-token reason. These terminal events drive the
handling above. Ordinary `response.completed` events retain `finishReason: stop`;
matching the output token count to the configured limit alone does not prove
truncation.

The daemon client's `IpcResponsesService` validates that the terminal
`IpcResponse` has `result.ValueKind == Object` and a non-empty `responseId`.
Both chat and Responses handlers reject duplicate terminals and content after
a terminal; clients validate typed terminal metadata before committing usage.

When the server handshake advertises `responses_ownership: true`, the CLI
opens a dedicated owner connection with `responses.open` and passes its
`owner_id` on each `responses.complete` request. Turns use separate
connections, so turn completion or cancellation does not end the conversation.
The daemon allows at most half of its IPC connection slots to be reserved for
Responses owners (eight of the default sixteen). An owner slot is held until
its connection closes. If none are available, `responses.open` returns
`responses_owner_limit` without starting a turn.
Normal disposal sends `responses.close` and waits for acknowledgment with a
timeout. Losing the owner connection, including on abrupt CLI exit, triggers
the same cleanup if the conversation is still open. The daemon cancels active and queued
turns, waits up to five seconds for the active turn to unwind, then attempts to
delete every stored root created by that owner. A turn that finishes late
cleans up any root it could not register.

The `owner_id` is a private handle shared only with that conversation's turn
connections. Supplying a `previous_response_id` does not transfer ownership of
that response. A stale owner id returns `responses_owner_closed`; interactive
chat can use `/clear` to start a new conversation.

With an older daemon, the CLI sends `responses.delete` on normal disposal
for each root it created. Both paths use the terminal chunk's `catalogName`
and delete the root via
`DELETE /v1/responses/{response_id}` for Public or
`DELETE /catalogs/local/v1/responses/{response_id}` for Local, preserving any
base URL prefix. An omitted catalog retains legacy Public behavior. Catalogs
other than `public` and `local` are rejected. Foundry Local cascades a
root deletion through retained descendants and drops their cached sessions.
Failed or disconnected HTTP generations are not committed by the Responses
server. If a completed response is committed but its terminal IPC frame cannot
be delivered, the daemon deletes that response before preserving the original
cancellation or transport failure.

**DTOs:**

- `ResponsesCompleteArgs` — `alias_or_id`, `input`, optional `previous_response_id`, `options`, and `owner_id`.
- `ResponsesDeleteArgs(string ResponseId, string? CatalogName = null)` — cleanup request whose `response_id` identifies the owned root and optional `catalog_name` identifies its store.
- `ResponseChunk` — carries `ContentDelta`, `FinishReason?`, `ResponseId?`, `CatalogName?`, `Refusal?`, `InputTokens?`, `OutputTokens?`, `TotalTokens?`. Terminal `CatalogName` records the resolved catalog; cleanup never re-resolves the model.
- `ResponseInputTurn` — carries `Role` and `Content` (list of `ResponseInputItem`).
- `ResponseInputItem` — union of text and image content items.

All DTOs are registered in `SdkJsonContext` for Native AOT serialization.

## Source files

The authoritative implementation lives in:

- `src\Foundry.Core\Daemon\Ipc\IpcMessage.cs`
- `src\Foundry.Core\Daemon\Ipc\IpcMessageVariants.cs`
- `src\Foundry.Core\Daemon\Ipc\IpcOps.cs`
- `src\Foundry.Core\Daemon\Ipc\ProtocolVersion.cs`
- `src\Foundry.Core\Daemon\Ipc\Contracts\*.cs`
- `src\Foundry.Daemon\Ipc\IpcOpRegistry.cs`
- `src\Foundry.Daemon\Ipc\IpcDispatcher.cs`
