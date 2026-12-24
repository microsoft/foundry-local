# JSON Output Reference

`foundry --output json ...` emits compact JSON for scriptable commands. Errors use the same structured envelope.

JSON output is intended for automation and integration. Do not parse text-mode tables.

## Common envelopes

`RenderSuccess` and mutations:

```json
{"success":true,"message":"Server stopped."}
```

`RenderInfo` (informational) emits an `info` field:

```json
{"success":true,"info":"Model 'phi-4-mini' is already cached. Use --force to download it again."}
```

`RenderWarning` emits a `warning` field:

```json
{"success":true,"warning":"--port and --idle-timeout were ignored because the existing daemon is already configured."}
```

## Common error envelope

```json
{"error":{"code":"INVALID_ARGUMENT","message":"--limit must be a positive integer.","hint":"Try '--limit 10'."}}
```

`error.code` is a stable uppercase token. `hint` is omitted when no remediation is available.

## JSON support matrix

| Command | JSON support | Envelope |
|---|---|---|
| `model list` | Yes | `{ "models": [...] }` or `{ "variants": [...] }` with `--variants` |
| `model info` | Yes | `{ "model": {...} }` |
| `model download` | Yes | `{ "success": true, "message": "..." }` on download or `{ "success": true, "info": "..." }` when already cached |
| `model load` | Yes | `{ "success": true, "message": "..." }` |
| `model unload` | Yes | `{ "success": true, "message": "..." }` |
| `model register` | Yes | `{ "success": true, "id": "...", "alias": "...", "folder": "...", "task": "...", "filesCopied": false, "folderRetained": true, "nextCommand": "..." }` |
| `model unregister` | Yes | `{ "success": true, "removedIds": [...], "filesPreserved": true }` |
| `complete` | Yes | `{ "model": "...", "text": "...", "finishReason"?: "...", "usage"?: {...} }` |
| `embed` | Yes | `{ "model": "...", "embeddings": [[...]], "promptTokens": 4, "totalTokens": 4 }` |
| `index create`, `index update`, `index rebuild` | Yes | `{ "name": "...", "model": "...", "source": "...", "indexPath": "...", "files": 2, "passages": 4, "embeddedPassages": 4, "unchangedFiles": 0, "missingFiles": 0, "prunedFiles": 0, "skippedFiles": 0 }` |
| `index update --dry-run` | Yes | `{ "name": "...", "model": "...", "source": "...", "indexPath": "...", "addedFiles": 1, "changedFiles": 0, "unchangedFiles": 1, "missingFiles": 0, "prunedFiles": 0, "skippedFiles": 0, "plannedPassages": 2, "changes": [{ "path": "...", "status": "added", "passages": 2 }] }` |
| `index search` | Yes | `{ "name": "...", "model": "...", "query": "...", "matches": [{ "path": "...", "startLine": 1, "endLine": 4, "text": "...", "score": 0.87 }] }` |
| `server start` | Yes | `{ "running": true, "webUrls": [...], "port": 5273, "idleTimeoutMinutes": 30 }` |
| `server stop` | Yes | `{ "success": true, "message": "Server stopped." }` |
| `server restart` | Yes | `{ "running": true, "webUrls": [...], "port": 5273, "idleTimeoutMinutes": 30 }` |
| `server status` | Yes | `{ "running": true, "state": "ready", ... }` |
| `server logs` | No | Raw log stream only; JSON mode returns `INVALID_ARGUMENT`. |
| `cache list` | Yes | `{ "models": [...] }` or `{ "variants": [...] }` with `--variants` |
| `cache location` | Yes | `{ "path": "...", "userSet": false }` |
| `cache cd` | Yes | `{ "success": true, "message": "..." }` |
| `cache remove` | Yes | `{ "success": true, "message": "..." }` |
| `config show` | Yes | `{ "settings": [...] }` |
| `config set` | Yes | `{ "success": true, "message": "..." }` |
| `config reset` | Yes | `{ "success": true, "message": "..." }` |
| `status` | Yes | diagnostics object |
| `report` | Yes | `{ "success": true, "message": "...", "body": "...", "openedBrowser": false, ... }` |
| `run` | No | Interactive; JSON mode returns `INVALID_ARGUMENT`. |
| `chat` | No | Interactive; JSON mode returns `INVALID_ARGUMENT`. |
| `transcribe` (no `--file`) | No | Interactive; JSON mode returns `INVALID_ARGUMENT`. |
| `transcribe --file <path>` | Yes | `{ "model": "...", "file": "...", "text": "...", "language": "...", "durationSeconds": 12.5 }` |

## Model list

For alias rows, `id`, `device`, and `executionProvider` reflect the SDK-selected variant. Automatic selection prefers a compatible cached variant, otherwise the best compatible variant, so the result can differ across machines and cache state. If none are compatible, alias lookup returns no model; catalog, variant, and cached listings remain visible for inspection and explicit-ID access.

```bash
foundry --output json model list --type chat --device gpu
```

```json
{"models":[{"alias":"phi-4-mini","source":"Public","id":"phi-4-mini-generic-gpu:1","displayName":"Phi 4 Mini","type":"Chat","device":"Gpu","executionProvider":"WebGpuExecutionProvider","fileSizeMb":2048,"cached":true,"loaded":false,"license":"MIT","supportsToolCalling":true}]}
```

With `--variants`:

```json
{"variants":[{"alias":"phi-4-mini","source":"Public","variantName":"CUDA GPU","variantId":"phi-4-mini-cuda-gpu:1","type":"Chat","device":"Gpu","executionProvider":"CUDAExecutionProvider","fileSizeMb":2048,"cached":true,"loaded":false}]}
```

Model and variant rows include `source`, either `Public` or `Local`. Local variant rows expose the registration's canonical ID as `variantId` and its group name as `alias`. Both `cache list` views include models available on disk from either catalog. `cache list --variants` uses the same variant envelope but includes only rows with `cached: true`, filtering before `--limit`. With `--verbose`, a Local row's `cachePath`, when available, is its registered folder. Bulk `cache remove` still targets only Public models; Local registrations require `model unregister`.

`cachePath` is nullable display metadata and is omitted from JSON when null. A non-cancellation SDK `FoundryLocalException` during path lookup is logged as a warning and leaves the row, ID, `source`, and cache flags intact. An alias row can have `cached: true` because a sibling is cached while its SDK-selected variant is uncached. Download-cache and variant paths require cache membership for the selected ID; a cached sibling is not sufficient. Local model rows use a separate registered-folder lookup irrespective of cache membership, even when only a sibling is cached. Cancellation, including nested typed SDK cancellation and wrapped inner `OperationCanceledException`, propagates. Missing display paths do not make load, download, or unregister failures successful.

## Embeddings

```powershell
foundry --output json embed <embedding-model> "First text" "Second text"
```

Example (vectors abbreviated here only):

```json
{"model":"embedding-model-cpu:1","embeddings":[[0.25,-0.5],[0.75,0.125]],"promptTokens":4,"totalTokens":4}
```

`embeddings[i]` corresponds to input argument `i`; actual vectors retain every
dimension. By default (`--input-format text`), `--file <path>` and `--stdin`
each produce one vector for the entire document, without line splitting.
With `--input-format jsonl`, they produce one vector per nonblank JSON string
record in source order; escaped newlines remain inside the decoded input.
JSONL is not valid with positional text. Malformed, non-string, decoded-blank,
or empty inputs fail with `INVALID_ARGUMENT` before model operations.
JSONL limits: 4,194,304 encoded UTF-16 document characters including separators,
1,048,576 per physical record excluding its separator, and 4,096 string records.
Do not combine input sources. Token counters
come from the SDK, not CLI estimates, and may be zero with SDK 2.5.0.
Failed, incomplete, empty, or non-finite
vectors are errors, never a successful partial batch. The response is a CLI DTO,
not the OpenAI HTTP `data`/`usage` envelope.

`--normalize none` (default) preserves raw vectors. `--normalize l2` emits new
float vectors using double-precision norms, with unchanged `model`,
`promptTokens`, and `totalTokens`. Zero norms produce `INTERNAL_ERROR`, not a
partial successful batch. Backend arrays are never mutated.
`--execution-provider <descriptor>` selects a unique existing embedding variant
of an alias by case-insensitive descriptor matching. Exact/bare variant IDs stay
pinned; unknown, incompatible, non-embedding, and ambiguous matches produce
`INVALID_ARGUMENT` before download/load. The `model` field is the selected
canonical ID; the response schema gains no provider or normalization fields.
Discover descriptors via `model list --type embedding --variants --output json`
and its `executionProvider` field. SDK 2.5.0 has no typed pooling or requested
output-dimension controls; neither is exposed through flags or untyped options.

## Ranking and typed decisions

```powershell
foundry rank <clm-model> --file .\ranking.json --output json
foundry decide <kev-model> --file .\decision.json --output json
```

Ranking input (the positional model is omitted from the body):

```json
{"context":{"locale":"en-US"},"question":"Best response?","answers":["First","Second"],"temperature":0.2}
```

Ranking output:

```json
{"model":"clm-cpu:1","ranked":[{"rank":1,"id":"1","index":1,"candidate":"Second","probability":0.82},{"rank":2,"id":"0","index":0,"candidate":"First","probability":0.18}]}
```

`id` preserves the SDK/native identifier while `index` maps directly to the
zero-based position in the submitted `answers` array. Current ranking models
encode the index as its decimal string id, but both fields are retained for SDK
alignment and future stable identifiers.

Decision input supports noul, choice, and score questions:

```json
{"state":{"ticket":42},"questions":{"escalate":{"type":"noul","instructions":"Escalate this ticket?"},"team":{"type":"choice","criteria":{"sales":"Sales","support":"Support"}},"priority":{"type":"score","criteria":["low","medium","high"]}}}
```

A `noul` question is a predicate and returns the probability that its condition
is true. Choice questions return a supplied key; score questions return a
numeric position on the supplied ordered scale.

Decision output preserves all SDK confidence, probability, legend, and billing
data in camelCase:

```json
{"model":"kev-cpu:1","answers":{"escalate":{"type":"noul","noul":0.78},"team":{"type":"choice","choice":"support","confidence":0.91,"probabilities":{"sales":0.09,"support":0.91}},"priority":{"type":"score","score":1.7,"confidence":0.8,"probabilities":{"0":0.05,"1":0.2,"2":0.75},"legend":{"0":"low","1":"medium","2":"high"}}},"usage":{"billingUnits":0}}
```

`billingUnits` is the usage value reported by the SDK. Local predictive
inference currently reports `0`; it is not a cloud billing charge.

`--stdin` accepts the same complete object. `--temperature` may accompany
`--file` or `--stdin` and overrides the JSON value. Ranking temperatures must
be greater than `0` and at most `100`; decision temperature is fixed at `1.0`.
Other request flags cannot be combined with `--file` or `--stdin`.
Duplicate/empty question IDs,
invalid JSON, empty ranking answers, unsupported question types, and sparse
criteria fail before catalog or lifecycle operations. Arbitrary
context/state/criteria/instructions values are carried as JSON values.

## Local indexes

```powershell
foundry index create docs --source .\docs --model <embedding-model> --output json
foundry index search docs "GPU setup" --top 3 --output json
foundry index update docs --prune --output json
```

`docs` is a user-chosen index name, not a reserved keyword.

Create/update/rebuild return the resulting collection's `files` and `passages` counts.
`embeddedPassages` counts this operation's inference work; `unchangedFiles` counts
current source files reused by content hash. `missingFiles` counts old files no
longer selected by the scan, including newly ignored files, before pruning;
`prunedFiles` counts those removed with `--prune`. Otherwise their passages remain.
`skippedFiles` counts skipped scan entries (an excluded directory counts as one
entry, not all its descendants). Empty supported files count as files but produce
no passages. `source` and `indexPath` are absolute paths.
Rebuild always re-embeds selected non-empty files, reports zero reused files,
and removes missing/excluded entries. Dry-run instead reports `addedFiles`,
`changedFiles`, and `plannedPassages` (passages requiring inference, not the total
collection size). `changes` are ordinal-path ordered, with statuses `added`,
`changed`, `unchanged`, `retained`, or `pruned`; retained/pruned entries were
missing or excluded. No inference or collection mutation occurs.
Create/rebuild provider selection changes only the canonical `model` value;
the response contract and saved-vector identity checks remain unchanged.

Search returns at most `--top` matches ordered by descending cosine score,
then ordinal path and start line. Scores are similarities, not probabilities.
`--min-score` is an inclusive threshold; `--path` restricts source files before
inference and ranking. Both options retain the same response shape.
Paths are relative to the saved source directory, or the basename for a
single-file source; line numbers are inclusive and one-based. `text` contains
the original normalized passage, without its embedding prefix. An empty
collection returns `matches: []` without model inference. Vectors are not
included in search responses.
An empty selected subtree also returns `matches: []` without inference.

The internal on-disk JSON is storage, not this response contract. It contains
unencrypted passages and vectors and must be protected accordingly. See
`CLI-REFERENCE.md` for collection limits and model-prefix behavior.

## Model info

```bash
foundry --output json model info phi-4-mini
```

```json
{"model":{"alias":"phi-4-mini","source":"Public","id":"phi-4-mini-generic-gpu:1","displayName":"Phi 4 Mini","type":"Chat","device":"Gpu","publisher":"Microsoft","license":"MIT","capabilities":"Text generation","fileSizeMb":2048,"contextLength":131072,"supportsToolCalling":true,"cached":true,"variants":[{"id":"phi-4-mini-generic-gpu:1","displayName":"Generic GPU","device":"Gpu","executionProvider":"WebGpuExecutionProvider","fileSizeMb":2048,"cached":true}]},"inputModalities":["text","image"]}
```

## Model registration

Model info includes `source` (`Public` or `Local`). For Local models, `modelPath`, when available, is the registered folder, not a downloaded cache entry; its lookup is independent of cache membership. It is nullable and omitted from JSON when null; Public models have no registered folder. A non-cancellation SDK `FoundryLocalException` during display-path lookup is logged as a warning and leaves model info available without `modelPath`, preserving the ID, `source`, cache flags, and variants. Cancellation, including nested typed SDK cancellation and wrapped inner `OperationCanceledException`, and other exception types are not suppressed.

```bash
foundry --output json model register /models/my-model my-model-generic-cpu:1 --task chat-completion
```

```json
{"success":true,"id":"my-model-generic-cpu:1","alias":"my-model","folder":"/models/my-model","task":"chat-completion","filesCopied":false,"folderRetained":true,"nextCommand":"foundry run my-model-generic-cpu:1"}
```

`folder` is the resolved absolute path. Registration does not copy assets; the caller must retain the original folder. The folder must already be compatible with ONNX Runtime GenAI and contain `genai_config.json` and its referenced assets, not arbitrary downloaded weights.

`--task` is required in JSON mode and never opens a menu. Allowed values are `chat-completion`, `vision-language-chat`, `embeddings`, `automatic-speech-recognition`, `coding`, `ranking`, and `decision`. The task menu is available only in an interactive text terminal. `nextCommand` suggests `foundry run <id>` for chat/coding/vision, `foundry transcribe --model <id>` for speech, `foundry model info <id>` for embeddings, `foundry rank <id>` for ranking, and `foundry decide <id>` for decision. Coding models use text-only chat and report type `Chat`, while the registration response preserves `"task":"coding"`. Embeddings metadata does not mean `foundry run` supports embeddings inference.

## Model unregistration

```bash
foundry --output json model unregister my-model --yes
```

```json
{"success":true,"removedIds":["my-model-generic-cpu:1","my-model-generic-gpu:2"],"filesPreserved":true}
```

A case-sensitive exact canonical ID takes precedence over alias matching and removes one registration. A case-insensitive alias removes all matching local registrations. Matching uses only `source: "Local"` variant rows; duplicate canonical IDs are removed once, and Public Catalog entries are excluded. If an alias matches multiple IDs, JSON mode requires `--yes` and never asks for confirmation. Without it, the command returns `INVALID_ARGUMENT` (exit 2), lists the matching IDs, and makes no removals. No local match returns `MODEL_NOT_FOUND` (exit 3). `removedIds` contains the canonical IDs successfully removed, not the input alias. Model files and their original folders are preserved. Loaded models must first be unloaded.

Bulk unregistration checks for loaded Local registrations before making changes. Preflight failures use the normal error envelope and remove nothing. Removals are sequential, not atomic. A failure or cancellation during removal returns one object and a nonzero exit code (130 for cancellation), preserving the original error code and hint:

```json
{"success":false,"removedIds":["my-model:1"],"failedId":"my-model:2","notAttemptedIds":["my-model:3"],"filesPreserved":true,"error":{"code":"INVALID_ARGUMENT","message":"Model is loaded.","hint":"Unload the model, check model list --variants, then retry by exact ID."}}
```

`removedIds` contains only confirmed successful removals. `failedId` identifies the attempted removal that did not return success; its actual state may be unknown after connection loss. `notAttemptedIds` contains IDs that this invocation never attempted to remove. Check current registrations before retrying. Successful unregistration retains the existing response shape.

## Completion

```bash
foundry --output json complete phi-4-mini "Say hello"
```

```json
{"model":"phi-4-mini-generic-gpu:1","text":"Hello!","finishReason":"stop","usage":{"promptTokens":8,"completionTokens":2,"totalTokens":10}}
```

`finishReason` is omitted independently when unavailable. Successful incomplete
Responses results use `length`: supported output-limit reasons and explicit
`incomplete_details: null` with visible output are normalized to that value.
Missing or unsupported incomplete reasons fail and do not produce a success envelope.
The complete `usage` object is omitted unless both prompt and completion counts
are authoritative;
the CLI never substitutes zeroes or estimated token counts. JSON mode does not
emit the text-mode `Generation:` diagnostic line, including with `--verbose`,
so the command produces exactly one JSON document.

Leading generated line breaks are normalized the same way regardless of stream
chunk boundaries. Spaces and tabs after the last leading line break are retained,
so indented content remains indented in the `text` property.

**Note:** The `foundry complete --output json` envelope has the same shape when `--image` is used. No `response_id` field is added, even though the daemon uses the Responses API transport internally for vision requests. The JSON shape remains stable across text-only and vision-augmented completions.

**Refusals:** When the model declines to answer (for example, a safety refusal on an image prompt), the refusal text is placed in the `text` field of the same envelope rather than a distinct `refusal` field. When the terminal response carries authoritative refusal content, `finishReason` is `refusal`.

**Output limits:** When the server explicitly sends `response.incomplete`
with reason `max_output_tokens` before visible output, the CLI returns
`GENERATION_LIMIT` (exit 7) rather than a success
envelope. A partial visible response retains its text and succeeds (exit 0);
other incomplete reasons fail with report-only diagnostics, except `incomplete_details: null`,
which can indicate context/session exhaustion. That response also retains
partial text when present; with no visible text it returns `INVALID_ARGUMENT`
(exit 2) with guidance to reduce the prompt/context or start a fresh session,
not increase `--max-tokens`.

**Bundled runtime:** SDK/Runtime 2.2.1 sends `response.incomplete` for
output-limited generation, with `incomplete_details.reason: max_output_tokens`.
Context/session exhaustion instead has null details. Ordinary completed
responses remain successful; token counts alone are not used to infer truncation.

**Invalid vision input:** Responses HTTP 400 rejections return
`INVALID_ARGUMENT` (exit 2), preserving the server diagnostic with guidance
to check the inputs and generation options or reduce oversized context.
An incomplete response with a missing or empty response ID instead returns
`INTERNAL_ERROR` (exit 1), even when no visible text was produced.

## Transcribe (file mode)

```bash
foundry --output json transcribe --model whisper-medium --file ./meeting.wav
```

```json
{"model":"whisper-medium-generic-cpu:1","file":"C:\\Users\\you\\meeting.wav","text":"This is a transcript.","language":"en","durationSeconds":12.5}
```

`language` may be `null` when neither the model reports a detected language nor `--language` was supplied. `durationSeconds` may be `null` for SDKs that do not surface a duration. Without `--file`, `foundry transcribe` is interactive and returns `INVALID_ARGUMENT` in JSON mode. With `--file`, `--model` is required so JSON mode never opens an interactive model picker. Live-streaming-only speech models also return `INVALID_ARGUMENT` when `--file` is supplied; pick a speech model that supports offline (file-based) transcription instead.

## Server status

```bash
foundry --output json server status
```

When running:

```json
{"running":true,"state":"ready","pid":12345,"webUrls":["http://127.0.0.1:5273"],"startedAt":"2026-05-11T20:12:34.0000000-07:00","uptime":"4m 12s","logFile":"C:\\Users\\you\\AppData\\Local\\foundry-local\\logs\\foundrylocald-20260511.log"}
```

When no daemon is running:

```json
{"running":false,"state":"not_running"}
```

`state` is one of `bootstrap`, `initializing`, `ready`, `stopping`, `failed`, or `not_running`.

`webUrls` are bound service roots, not catalog-specific OpenAI base URLs. Append `/v1/` for Public models or `/catalogs/local/v1/` for registered Local (BYOM) models after removing any trailing slash from the root. Text-mode startup and status output label both API base URLs.

## Cache

```bash
foundry --output json cache location
```

```json
{"path":"C:\\Users\\you\\.foundry\\models","userSet":false}
```

```bash
foundry --output json cache remove phi-4-mini --force
```

```json
{"success":true,"message":"Removed 'phi-4-mini' from the cache."}
```

When nothing is cached:

```json
{"success":true,"message":"No cached models to remove."}
```

## Configuration

```bash
foundry --output json config show
```

```json
{"settings":[{"key":"port","value":"auto","userSet":false},{"key":"cache-directory","value":"C:\\Users\\you\\.foundry\\models","userSet":false},{"key":"idle-timeout-minutes","value":"disabled","userSet":false}]}
```

## Diagnostics

```bash
foundry --output json status
```

```json
{"system":{"operatingSystem":"Windows 11","architecture":"X64","dotNet":"9.0.0","cpu":"AMD Ryzen","logicalCores":16,"physicalCores":8,"gpus":[{"name":"NVIDIA GeForce RTX","vendor":"NVIDIA","videoMemoryBytes":8589934592}],"gpuUtilizationPercent":12.5,"totalMemoryBytes":34359738368,"availableMemoryBytes":17179869184,"diskPath":"C:\\","diskTotalBytes":1000204886016,"diskFreeBytes":512000000000},"service":{"state":"ready","ready":true,"webUrls":["http://127.0.0.1:5273"],"cliVersion":"0.12.1","daemonVersion":"0.12.1","protocolVersion":2,"sdkPackageVersion":"2.2.1","runtimePackageVersion":"2.2.1","ortPackageVersion":"1.32.0","ortGenAiPackageVersion":"0.20.0","foundryLocalSdkVersion":"2.2.1","foundryLocalRuntimeVersion":"2.2.1","foundryLocalCoreVersion":"2.2.1","ortVersion":"1.32.0","ortGenAiVersion":"0.20.0"},"models":{"available":42,"loaded":1,"cached":3},"connectivity":{"localServiceReachable":true,"modelRegistryReachable":true},"warnings":[]}
```

Package versions come from the bundled manifest when the daemon is not running.
The `foundryLocalCoreVersion`, `ortVersion`, and `ortGenAiVersion` fields remain
as package-valued compatibility aliases. `nativeRuntimeVersion` and
`nativeOrtVersion` appear only when native versions were actually detected.

## Report

```bash
foundry --output json report
```

```json
{"success":true,"message":"Review this report before sharing.","body":"## Problem\n...","openedBrowser":false,"copiedToClipboard":false}
```

The `body` contains the report preview as Markdown. `--copy` copies it to the
clipboard. `--open` opens the GitHub issue form and adds its plain `url` to the
response; the URL never contains the report.
