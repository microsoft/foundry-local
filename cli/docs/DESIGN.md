# UX Design

This document describes the implemented user experience for `foundry`. For exhaustive command syntax, see [CLI-REFERENCE.md](CLI-REFERENCE.md). For JSON output contracts, see [JSON-API-REFERENCE.md](JSON-API-REFERENCE.md).

## UX goals

- Keep local AI workflows discoverable from the terminal.
- Prefer explicit, predictable command behavior over hidden daemon details.
- Provide scriptable JSON for automation and clean text output for humans.
- Keep help, notes, errors, and progress messages concise and professional.
- Avoid leaking native SDK noise into user output.

## Command model

`foundry` has six user-facing areas:

| Area | Commands | Purpose |
|---|---|---|
| Model | `model`, `cache` | Discover, inspect, download, load, unload, and prune local models. |
| Run | `run`, `chat`, `complete`, `embed`, `transcribe` | Execute chat, embedding, and speech models. |
| Search | `index create`, `index search`, `index update`, `index rebuild` | Build and retrieve passages from local document collections. |
| Server | `server` | Start, stop, restart, inspect, and troubleshoot the local daemon. |
| Setup | `config` | Persist CLI preferences. |
| Support | `status`, `report` | Collect diagnostics and file support reports. |

Root help uses the same grouping so users can quickly find the right command family.

## Output modes

### Text mode

Text mode is the default. It uses:

- Tables for lists and diagnostics.
- Short status lines for actions and notes.
- Progress bars for model and execution-provider downloads.
- Interactive pickers when a model argument is omitted and the terminal supports interaction.

Status line labels:

| Kind | Prefix | Use |
|---|---|---|
| Success | `success:` | Completed mutations such as download, load, stop, config set, or cache remove. |
| Warning | `warning:` | Destructive or daemon-affecting choices that need attention. |
| Info | `note:` | Neutral guidance, status, or no-op messages. |
| Error | `error:` | Classified failures with optional `Hint:` line. |

Messages should be short, sentence-cased, and actionable. Prefer `Use 'foundry ... --help' ...` over vague instructions.

### JSON mode

JSON mode is selected with `--output json` or `-o json`. It is available only for scriptable commands. Interactive commands reject it with `INVALID_ARGUMENT` so scripts fail clearly instead of hanging.

JSON mode must not write ANSI escapes or progress output into response envelopes.

`embed` is non-interactive and requires an explicit model. It accepts a batch of
quoted positional texts, a whole UTF-8 file via `--file`, or redirected input via
`--stdin`. Exactly one source is allowed. Full ordered vectors and SDK usage
counters are emitted as JSON in both output modes; JSON mode also suppresses
progress. Non-embedding targets fail before download/load.

Defaults remain whole-document text and raw vectors (`--input-format text`,
`--normalize none`). Explicit JSONL accepts one JSON string per nonblank
file/stdin record, preserving escaped newlines, and rejects positional use,
malformed/non-string/decoded-blank records, and empty batches before model
operations. Reads are cancellable and bounded to 4,194,304 encoded UTF-16
characters per document, 1,048,576 per physical record, and 4,096 string records.
Explicit L2 normalization uses double-precision norms and new float arrays;
zero norms fail without partial success, and SDK results/usage remain intact.
`--execution-provider <descriptor>` matches discovered names case-insensitively,
not a hard-coded provider enum. Alias selection requires one matching embedding
variant in the same catalog source. Exact/bare variant IDs stay pinned; unknown,
incompatible, non-embedding, or ambiguous choices fail before download/load.
This is variant selection, not runtime configuration. The SDK 2.5.0 managed API
has no typed embedding pooling or output-dimension request; no speculative flags
or untyped `AdditionalOptions` keys are exposed.

`index` builds on that primitive rather than changing `embed`: `create` saves a
text/Markdown collection, `search` returns ranked passages with source locations,
and `update` reuses unchanged files. Creation requires an explicit embedding
model. Its exact identity and optional document/query prefixes are persisted so
later queries cannot silently switch vector spaces. Chunk budgets, overlap, and
include/exclude globs are also persisted; updates cannot silently change them.
An explicit `rebuild` replaces supplied settings, re-embeds all selected files,
and removes missing/excluded entries atomically. Search performs retrieval only,
never implicit chat; optional path and score filters narrow the result set.
Create/rebuild can select an existing variant with `--execution-provider`; the
exact selected ID is saved and reused. Switching provider on rebuild requires
an explicit model alias rather than silently retargeting the saved exact ID.
Text mode shows progress and readable passages; JSON mode emits one typed
summary or match envelope. Missing/excluded files remain until explicit `--prune`.
Small collections use AOT-safe JSON persistence and exact cosine search, avoiding
an additional native database dependency.

`update --dry-run` reports planned work without inference or index mutation.
Embedding work uses bounded cross-file batches to reduce CLI-to-daemon requests;
the SDK processes each input separately, so `--batch-size` does not configure
native model batching. Exact search uses a bounded top-k queue and
reuses validated vector norms rather than sorting every passage. Failed batches
or rebuilds preserve the old collection, and unchanged updates avoid rewriting it.

## Model selection

Model arguments accept:

- Alias, such as `phi-4-mini`.
- Model id.
- Variant id.
- A close or partial match, when fuzzy resolution can prompt in text mode.

Fuzzy suggestions use dependency-free, threshold-banded Levenshtein distance.
Matching prefixes and suffixes are trimmed before comparison, and distances
above the caller's cutoff are rejected early. Exact distances within the
cutoff preserve ranking and case-insensitive alphabetical tie-breaking.
Short comparisons use stack scratch buffers; longer inputs rent pooled
buffers. No parallel workers or explicit SIMD are required.

If a model argument is omitted in text mode, the CLI opens a picker scoped to the command:

| Command | Picker contents |
|---|---|
| `chat` | Chat-capable models. |
| `run` | Chat and speech models. |
| `transcribe` | Speech models. |
| `model info` | All catalog models. |
| `model download` | Device-optimized variants. |
| `model load` | Device-optimized variants. |
| `model unload` | Loaded models. |
| `cache remove` | Cached models. |

Pickers sort loaded models first, cached models second, and available models last. Filled and hollow glyphs distinguish loaded and cached entries so the cue survives no-color environments.

In non-interactive or JSON mode, required model arguments must be passed explicitly.

## Chat UX

`foundry chat [model]` starts an interactive chat loop. It resolves the model, downloads and loads it if needed, then streams responses by default.

Key options:

- `--system <prompt>` seeds the system prompt.
- `--no-stream` renders responses after completion.
- `--max-tokens <count>` sets a per-turn generation cap.
- `--temperature <value>` sets sampling temperature from `0.0` through `1.0`.

Chat slash commands include help, exit, clear, history, context, system prompt, file context, copy, tuning, and voice controls.

### Vision and multimodal chat

`foundry chat --image` and `foundry complete --image` accept local image files when the target model is `ModelType.Multimodal`. The `--image` flag is repeatable and supports two parsing forms:

```bash
foundry chat <vision-model> --image a.png --image b.png
foundry chat <vision-model> --image a.png b.png
```

**Validation rules:**

- Supported formats: PNG, JPEG, WEBP (magic-byte sniffed).
- Per-image limit: 15 MB.
- Per-request limits: 40 MB total, 6 images maximum.
- Maximum dimensions: 8192×8192 pixels.
- Windows-style quotes (`"path"`) are stripped.

Images are pre-attached to the first user turn in `chat` or to the single prompt in `complete`.

**In-session `/image` slash command:**

The `/image <path>` slash command queues an image to be sent with the **next** user turn. On success, it renders:

```
📎 Attached filename.png (1.2 MB)
```

The pending queue is preserved on per-turn Ctrl+C and on `FoundryException` errors so the user can retry without re-typing `/image`. It is cleared on successful submission, `/clear`, and on non-multimodal rejection.

**Sticky transport switching:**

Once a chat session sends an image, every subsequent turn—including text-only follow-ups—goes through the Responses API (chained via `previous_response_id`) so the model retains image context. This is a deliberate "sticky" behavior: the transport does **not** automatically switch back to the FFI chat-completions path on text-only follow-ups.

`/clear` is the only way to reset the transport and discard the Responses state, returning the session to the FFI path.

**History and context display:**

- `/history` shows image attachments as `[image: filename.png]` markers alongside text content.
- `/context` lists pending attachments and keeps the default view compact:
  estimated context plus meaningful last-turn outcomes such as
  `Output limit reached.` It suppresses the ordinary `stop` reason and
  per-turn metrics.
- `/context details` adds last-turn known usage and timing, cumulative
  `Session known usage`, and the per-message estimated-token table.

## Completion UX

`foundry complete <model> <prompt>` is stateless and scriptable. It is the preferred CLI command for automation that needs a single generated response.

Text mode renders markdown at the end unless `--stream` is set. JSON mode returns:

```json
{"model":"...","text":"..."}
```

Default completion text omits generation diagnostics. `--verbose` writes one
post-success `Generation:` line to stderr that combines authoritative usage and
finish metadata with client-observed timing; JSON mode, failures, and
cancellations do not emit that line. Existing setup and progress rendering is a
separate contract and is unchanged.

The shared generation collector makes the leading prefix chunk-independent. It
suppresses leading line breaks while retaining spaces and tabs after the last
leading line break, preserving indented code. Whitespace-only output retains its
existing empty-output or generation-limit classification.

## Transcription UX

`foundry transcribe` starts an interactive speech transcription session, or — with `--file <path>` and an explicit `--model` — runs a one-shot non-interactive transcription and exits. Users can choose a speech model with `--model` or, for interactive sessions, from a picker; they can also provide an optional language hint with `--language`. Live-streaming-only speech models cannot transcribe files; `--file` against such a model returns `INVALID_ARGUMENT`, and the `/add` slash command is hidden from those interactive sessions.

Interactive transcribe sessions own file and microphone flows through slash commands and key handling, and reject JSON output. Non-interactive `transcribe --file` supports JSON output with a single transcript response.

Transcription `/ask` and `/summarize` use the same generation collector as chat
and completion. A whitespace-only `length` result is reported as a generation
limit, commits no model output, and leaves the interactive transcription session
ready for the next command.

## Smart routing

`foundry run [model]` chooses the right interactive experience after resolving the model:

- Chat models route to the chat session.
- Speech models route to the transcription session.
- Unsupported model types fail before download with a clear hint.

## Server UX

The daemon is an implementation detail, but users can manage it explicitly:

- `server start` starts the daemon and local OpenAI-compatible SDK service.
- `server stop` stops the daemon.
- `server restart` stops the daemon if it is running, then starts it again with start-style options.
- `server status` shows state, URLs, PID, uptime, and logs.
- `server logs` shows or follows daemon and SDK logs.

The daemon persists by default. Idle shutdown is opt-in through `--idle-timeout` or configuration.

## Configuration UX

Configuration commands show both values and sources. Supported keys:

- `port`
- `cache-directory`
- `idle-timeout-minutes`

Changing daemon-affecting settings prompts to stop the daemon unless `--force` is provided.

## Diagnostics UX

`foundry status` provides support-ready diagnostics: system, service, model, connectivity, and warnings. `--copy` copies Markdown diagnostics to the clipboard.

`foundry report` previews an issue report without local paths, endpoints, or free-form warnings and failure details. `--copy` copies it; `--open` opens the issue form without sending the report.

## Accessibility

- Status meaning is never communicated by color alone.
- Tables use readable labels and simple glyphs.
- JSON output is plain UTF-8 and ANSI-free.
- Interactive commands provide non-interactive failure messages instead of blocking indefinitely.

## Non-functional principles

These cross-cutting design principles inform every command and renderer.

### Privacy

Inference runs locally through Foundry Local. Catalog refreshes and downloads use the network, and the runtime may send [usage telemetry](../../sdk/cpp/docs/Privacy.md). Opening an issue form does not send CLI diagnostics; users review and paste the summary themselves.

### Reliability

- Help and version paths must not start the daemon.
- JSON output must not be polluted by progress lines or ANSI escape codes.
- Errors are classified and rendered with actionable hints where possible.
- Cancellation exits cleanly (no envelope emitted in either text or JSON mode).

### Performance

- The CLI is Native AOT-published for fast startup.
- Service resolution must be side-effect free (resolving a service must not spawn the daemon).
- SDK initialization is isolated to the daemon and occurs only when needed.

### Accessibility (cross-cutting)

In addition to the rendering rules in the section above:

- Symbols pair with color so meaning survives no-color and screen-reader environments.
- Interactive-only commands fail clearly in non-interactive automation paths instead of hanging.
