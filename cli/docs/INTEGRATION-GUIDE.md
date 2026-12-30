# Integration Guide

This guide is for tools that use `foundry` as a local AI backend: editors, IDE extensions, agent frameworks, test harnesses, and scripts.

## Integration principles

- Invoke the public `foundry` CLI. Do not invoke `foundrylocald` directly; it is a private implementation file shipped beside the CLI.
- Prefer `--output json` for automation. Text output is optimized for humans and may change for readability.
- Treat `foundry server start` as idempotent. If the daemon is already running, the command succeeds and reports the existing service.
- Use `foundry server restart` when automation needs to apply new start options to a fresh daemon process.
- Use `server status` to discover the daemon state and local web service URLs.
- Keep model lifecycle explicit in scripts: list, download, load, complete or call the local HTTP service, then unload if needed.

## Recommended startup flow

```bash
foundry server start --port 5273
foundry --output json server status
foundry model download phi-4-mini
foundry model load phi-4-mini
```

The daemon persists by default. Use `--idle-timeout <minutes>` or the `idle-timeout-minutes` config key to stop it after a period with no CLI requests in flight. Direct HTTP requests are not tracked and may be interrupted if idle shutdown is enabled. Leave it disabled when serving direct HTTP traffic.

## Discovering the local service

The daemon hosts the Foundry Local SDK web service, including OpenAI-compatible HTTP endpoints exposed by the SDK. Integrations should discover URLs instead of assuming a port:

```bash
foundry --output json server status
```

Example:

```json
{"running":true,"state":"ready","webUrls":["http://127.0.0.1:5273"],"pid":12345}
```

`webUrls[0]` is the bound service root. For OpenAI-compatible clients, remove any trailing slash and append `/v1/` for Public Catalog models or `/catalogs/local/v1/` for Local (BYOM) models. For example, a local model on port 55796 uses `http://127.0.0.1:55796/catalogs/local/v1/`, not `http://127.0.0.1:55796/v1/`. The JSON model row's `source` identifies the catalog; text-mode startup and status output label both API URLs.

If `running` is false, run `foundry server start`. If `state` is `bootstrap` or `initializing`, retry with backoff until `ready` or `failed`.

The HTTP service binds to loopback and does not authenticate callers. Treat it
as a local development endpoint: other processes on the same host may be able
to use it. Do not expose it directly to untrusted clients.

## Model selection

Use JSON catalog commands rather than scraping tables:

```bash
foundry --output json model list --type chat --device gpu
foundry --output json model list --variants --type chat
foundry --output json model info phi-4-mini
```

Model arguments accept aliases, model ids, and variant ids. The SDK resolves aliases to a compatible cached variant first, otherwise the best compatible variant; alias lookup returns no model if none are compatible. For deterministic automation prefer the resolved `id` or `variantId` returned by JSON output. Unavailable-EP variants remain visible in catalog, variant, and cached listings, but explicit loads still require a usable execution provider.

## One-shot completion

For simple text generation, `complete` is the easiest scriptable path:

```bash
foundry --output json complete phi-4-mini "Generate a commit message"
```

Response:

```json
{"model":"phi-4-mini-generic-gpu:1","text":"Add diagnostics report command"}
```

`complete` automatically ensures the model is cached and loaded before requesting completion.

Pass short options separately: write `-v -s` instead of `-vs`, and `-m 128` instead of `-m128`.
Arguments starting with `@` are passed literally, not expanded as response files.
For literal text starting with a hyphen, put it after the `--` option terminator.

## Embeddings

Use `embed` for local vector generation without managing HTTP request formats:

```powershell
foundry model list --type embedding
foundry --output json embed <embedding-model> "First document" "Second document"
foundry --output json embed <embedding-model> --file .\document.txt
Get-Content -Raw .\document.txt | foundry --output json embed <embedding-model> --stdin
foundry --output json embed <embedding-model> --file .\documents.jsonl --input-format jsonl --normalize l2
foundry model list --type embedding --variants --output json
foundry --output json embed <embedding-model> "Hello" --execution-provider "<descriptor>"
```

The command resolves the exact variant and ensures it is downloaded and loaded.
Read `embeddings[i]` as the vector for input `i`; file/stdin content is a single
input by default (`--input-format text`). `--input-format jsonl` instead accepts
one JSON string per nonblank record, preserving escaped newlines within each
input. Do not use JSONL with positional texts. Invalid/non-string/decoded-blank
records and empty batches fail before catalog access. JSONL reads honor
cancellation and cap encoded UTF-16 characters at 4,194,304 per document
(including separators), 1,048,576 per physical record (excluding its separator),
and 4,096 nonblank string records. Transport/model limits still apply.
Use exactly one input source. See
`JSON-API-REFERENCE.md` for the CLI response shape.

Vectors are raw by default (`--normalize none`). `--normalize l2` computes
double-precision norms and emits new float vectors; zero norms fail without
partial success or backend mutation. Token counters and dimensions are unchanged.
Pass the discovered `executionProvider` descriptor, not a guessed CUDA spelling.
Matching is case-insensitive; an alias must have exactly one matching embedding
variant in its catalog source. Exact/bare variant IDs stay pinned and must match
the provider themselves. Unknown, incompatible, non-embedding, and ambiguous
matches fail before download/load. Selection uses existing catalog/lifecycle IPC,
not a runtime override or new operation. SDK 2.5.0 has no typed embedding pooling
or requested output-dimension controls, so these are not CLI options.

The daemon's SDK web service remains separate from CLI IPC. Text chat uses typed
`ChatSession`, vision uses the loopback Responses API, speech uses typed
`AudioSession`, and `embed` uses typed `EmbeddingsSession`. The SDK also exposes
an OpenAI embedding client, but `embed` does not depend on that obsolete client
factory or add a new HTTP route. Discover `webUrls` when integrating with the
SDK's HTTP service rather than assuming the CLI command is an HTTP endpoint.

## Local document retrieval

Use `index` when you want source passages instead of raw vectors:

```powershell
foundry index create docs --source .\docs --model <embedding-model> --output json
foundry index search docs "GPU setup" --top 3 --output json
foundry index update docs --output json
foundry index update docs --dry-run --prune --output json
foundry index search docs "GPU setup" --path guides --min-score 0.6 --output json
foundry index rebuild docs --chunk-bytes 2048 --overlap-bytes 256 --output json
```

`docs` is an arbitrary index name. The source directory is selected separately
with `--source`; `--path guides` filters to its `guides` subtree, if present.

Use the same absolute `--index-dir` across invocations from different working
directories. Search returns paths, one-based inclusive line ranges, passage
text, and cosine scores; it does not generate answers. Updates reuse unchanged
files and preserve missing/excluded files unless `--prune` is supplied. The
exact embedding variant and optional query/document prefixes are saved on
creation, along with chunk size/overlap and source filters. Updates reuse those
settings. Rebuild atomically re-embeds all selected source files, permits explicit
model/settings replacement, and removes missing/excluded entries. Dry-run returns
a typed file-change preview without inference or index mutation.
Embedding batches are bounded; tune `--batch-size` on create/update/rebuild or
use 1 for single-input models. See `CLI-REFERENCE.md` for prefix setup, filter
syntax, byte budgets, legacy-storage compatibility, and collection limits.
Create/rebuild also accept `--execution-provider` to select an existing embedding
variant; its exact ID is persisted. Provider selection is not a runtime override.

Indexes contain unencrypted document text. Manage access and backups as you
would for the source documents; Git working-tree scans require Git to honor
ignore rules. No additional HTTP endpoint or daemon operation is introduced.

## Calling a multimodal model

Multimodal (vision-capable) models accept image inputs through the `--image` flag on `foundry chat` and `foundry complete`:

```bash
# Find a vision model
foundry model list --type multimodal

# One-shot completion with an image
foundry --output json complete <vision-model> --image ./photo.png "What is in this image?"

# Interactive chat with pre-attached images
foundry chat <vision-model> --image ./diagram.png --image ./screenshot.png
```

The `--image` flag is repeatable. Within a `chat` session, use the `/image <path>` slash command to queue an image for the next turn.

**Validation limits:** 15 MB per image, 40 MB total per request, 6 images maximum, 8192×8192 pixel maximum dimensions. Supported formats: PNG, JPEG, WEBP.

If `--image` is used with a non-multimodal model, the command fails fast with a hint pointing to `foundry model list --type multimodal`.

For automation, prefer `foundry complete --output json` with `--image` over scripting interactive `chat` sessions.

## Long-running interactive commands

The following commands are interactive and intentionally reject `--output json`:

- `foundry run`
- `foundry chat`
- `foundry transcribe`
- `foundry server logs`

Use them for terminals, not automation. For automation, use `complete`, JSON catalog/config/cache commands, `server status`, and the daemon's local HTTP service.

`foundry transcribe` accepts audio-file input via the in-session `/add <path>` slash command on every platform. Live microphone recording for `transcribe` and `chat /voice` is supported on Windows and macOS and is not registered as a slash command on Linux. On macOS, the first recording triggers a system microphone-permission prompt. See the platform matrix in `docs/CLI-REFERENCE.md` for the full feature/platform breakdown.

## Configuration for integrations

Useful keys:

| Key | Purpose |
|---|---|
| `port` | Preferred local service port. |
| `cache-directory` | Model cache location. |
| `idle-timeout-minutes` | Optional idle shutdown based on CLI requests only. Direct HTTP requests do not count. Use `0`, `off`, `none`, or `null` to disable. |

Examples:

```bash
foundry config set port 5273 --force
foundry config set cache-directory D:\Models\Foundry --force
foundry config show --output json
```

Environment variables that the CLI honours:

| Variable | Purpose |
|---|---|
| `FOUNDRYLOCAL_HOME` | Override the location of the `~/.foundry` directory (and therefore `config.json`). |
| `FOUNDRYLOCAL_SERVER_PORT` | Default server port (overridden by `--port`). |
| `FOUNDRYLOCAL_NO_COLOR` | Set to any value to disable ANSI colour output. |
| `FOUNDRYLOCAL_FORCE_COLOR` | Set to any value to force ANSI colour output, even on a non-TTY. |

CLI options take precedence over environment values, which take precedence over persisted config, which take precedence over built-in defaults.

## Diagnostics and support

Use diagnostics when reporting integration failures:

```bash
foundry --output json status
foundry server logs --lines 200
foundry report
```

`foundry report` previews a diagnostics summary for a public issue. Use
`foundry report --copy --open` to copy it and open the issue form separately.
Review the summary before pasting it into GitHub.

## Process and packaging notes

Installers ship two binaries together:

- `foundry`: public CLI and supported integration entry point.
- `foundrylocald`: private daemon spawned by the CLI from the same install directory.

Do not put `foundrylocald` on PATH, launch it directly, or depend on its command-line arguments. Its IPC protocol is internal and may change without compatibility guarantees.
