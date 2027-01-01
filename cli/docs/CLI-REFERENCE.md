# Foundry Local CLI Reference

This is the current user-facing command reference for `foundry`.

## Global options

| Option | Values | Description |
|---|---|---|
| `--output`, `-o` | `text`, `json` | Output format. Defaults to `text`. JSON is supported by scriptable commands only. |
| `--verbose`, `-v` | | Enable additional diagnostics. The option is accepted before or after subcommands. |
| `--help` | | Show help for the current command. |
| `--version` | | Show the CLI version. |

## Environment variables

| Variable | Purpose |
|---|---|
| `FOUNDRYLOCAL_HOME` | Override the location of the `~/.foundry` directory. |
| `FOUNDRYLOCAL_SERVER_PORT` | Default server port. CLI `--port` takes precedence. |
| `FOUNDRYLOCAL_NO_COLOR` | Set to any value to disable ANSI colour output. |
| `FOUNDRYLOCAL_FORCE_COLOR` | Set to any value to force ANSI colour output, even on a non-TTY. |

Effective settings are resolved in this order: CLI option → environment variable → persisted config → built-in default.

The CLI starts the daemon in the user profile directory (or beside the daemon
executable if the profile directory is unavailable), not in the invoking shell's
working directory. Relative cache and Foundry home paths still resolve from the
invoking shell when the daemon starts. On Unix, the socket path must fit the
platform's length limit after resolving it to an absolute path.

For troubleshooting, persist debug logging before starting a new daemon:

```text
foundry config set log-level debug
```

Logs are written to `~/.foundry/logs/foundrylocald-YYYY-MM-DD.log` (or the directory
under `FOUNDRYLOCAL_HOME`). Because logging level is a daemon setting, the CLI
prompts to stop a running daemon so the new level applies on its next start. Use
`--force` to skip that confirmation, or run `foundry server restart` afterward.

## Exit codes

| Code | Meaning |
|---:|---|
| 0 | Success. |
| 1 | Internal error or insufficient memory. |
| 2 | Invalid command, option, or argument, including context-overflow input errors. |
| 3 | Model not found. |
| 4 | Daemon or local service error. |
| 5 | Network or SSL/TLS error. |
| 6 | Permission denied or file/disk I/O error. |
| 7 | `GENERATION_LIMIT`: output-token limit reached without visible assistant output. Increase `--max-tokens` and try again. |
| 130 | Cancelled by the user. |

Output-limited generation with partial visible output remains successful (exit 0).

## Model commands

### `foundry model`

Discover, inspect, download, register, load, and unload local models.

```bash
foundry model --help
```

### `foundry model list`

List Public Catalog models and Local registrations with optional filters. JSON rows identify their catalog with `source` (`Public` or `Local`).

Aliases: `foundry model ls`

```bash
foundry model list
foundry model list --type chat --device gpu --limit 10
foundry model list --variants --cached --verbose
foundry --output json model list --type speech
```

| Option | Description |
|---|---|
| `--device <kind>` | Filter by device kind: `cpu`, `gpu`, or `npu`. |
| `--type <task>` | Filter by model task: `chat`, `speech`, `embedding`, `multimodal`, `ranking`, or `decision`. |
| `--cached` | Show only models present in the local cache. |
| `--loaded` | Show only models currently loaded in memory. |
| `--search <query>` | Match alias, display name, or model id. With `--variants`, also matches variant id and execution provider. |
| `--limit <n>` | Limit rows. Must be greater than zero. |
| `--verbose`, `-v` | Include additional metadata columns. |
| `--variants` | Show one row per device-optimized variant. |

Default text output orders rows by status (loaded, then cached, then the rest), then by hardware preference within each band. JSON output preserves catalog order.

The SDK selects the default variant for the catalog view and alias-based `info` / `run` / `load` / `download`: it prefers a cached variant with an available execution provider, otherwise the best compatible variant. If none are compatible, alias lookup returns no model, but catalog, variant, and cached listings remain visible for inspection. Pass an explicit variant id (e.g. `phi-4-mini-generic-gpu:1`) to target a specific one; loading it still requires a usable execution provider. `--cached` and `--loaded` continue to show the exact cached or loaded variants.

Paths are optional display metadata. A non-cancellation SDK `FoundryLocalException` during path lookup is logged as a warning and leaves the path unavailable without dropping the model or variant, changing its ID or source, or clearing cache flags. Stale or missing paths therefore do not block catalog list/info, loaded, cached, or variant inspection. Download-cache and variant paths require cache membership for the selected ID, not just a cached sibling. Local model list/info uses a separate registered-folder lookup irrespective of cache membership, even when only a sibling is cached. Cancellation, including nested typed SDK cancellation and wrapped inner `OperationCanceledException`, propagates. This tolerance applies only to display paths: load, download, and unregister failures remain errors.

Text output with `--variants` orders loaded variants first, then cached, then available. Within each status group, variants sharing an alias are adjacent and repeated model-level cells are hidden. JSON retains every alias and the catalog order.

### `foundry model info [model]`

Show model details, variants, size, and hardware targets.

```bash
foundry model info phi-4-mini
foundry model info phi-4-mini-cuda-gpu:1
foundry --output json model info phi-4-mini
```

If `model` is omitted in text mode, an interactive picker opens. In JSON mode, pass the model explicitly.

### `foundry model download [model]`

Download a model or variant into the local cache.

```bash
foundry model download phi-4-mini
foundry model download phi-4-mini --force
```

| Option | Description |
|---|---|
| `--force`, `-f` | Re-download even if the model is already cached. |

If `model` is omitted in text mode, an interactive variant picker opens. In JSON mode, pass the model explicitly.

### `foundry model load [model]`

Load a downloaded model into the local daemon. If the model is not cached, the CLI downloads it first.

```bash
foundry model load phi-4-mini
```

If `model` is omitted in text mode, an interactive variant picker opens. In JSON mode, pass the model explicitly.

### `foundry model unload [model]`

Unload a model from the daemon.

```bash
foundry model unload phi-4-mini
```

If `model` is omitted in text mode, the picker shows currently loaded models.

### `foundry model register <path> <model-id>`

Register an existing, compatible ONNX Runtime GenAI model directory in the local catalog. This is not an importer or converter for arbitrary model downloads: the folder must contain `genai_config.json` and compatible model assets referenced by that configuration. Registration records the path and metadata; it does not copy or take ownership of the model assets. Keep the original folder available after registration. `model-id` must use `<name>:<version>` form.

Both absolute and relative paths are supported. Relative paths resolve against the invoking CLI's current working directory, not the daemon's working directory or the CLI installation directory. The CLI sends the resolved absolute path for registration; missing-directory and missing-configuration errors identify that resolved path.

Registration rejects aliases or canonical IDs that match a Public Catalog model, using the normal model-resolution rules. Choose a distinct local model name if a conflict is reported. The local alias is the ID's name without its version and, when present, the exact `-generic-cpu`, `-generic-gpu`, or `-generic-npu` suffix. Multiple local versions and variants may share an alias as long as their canonical IDs are unique. If a later catalog refresh introduces a public/local conflict, a lookup matching both catalogs fails with an actionable ambiguity error instead of silently selecting the public model. Unregister the conflicting local model and register it with a distinct name.

```bash
foundry model register C:\models\my-model my-model-generic-cpu:1 --task chat-completion
foundry model register C:\models\my-coder my-coder-generic-cpu:1 --task coding --supports-tool-calling --supports-reasoning
foundry model register /models/my-vision-model my-vision-model:1 \
	--task vision-language-chat --display-name "My vision model" \
	--device gpu --execution-provider CUDAExecutionProvider --context-length 4096
```

| Option | Description |
|---|---|
| `--task <task>` | Required task metadata: `coding`, `chat-completion`, `vision-language-chat`, `automatic-speech-recognition`, or `embeddings`. If omitted in an interactive text terminal, a task menu opens in this order. Scripts, redirected input/output, and JSON mode must pass it explicitly. |
| `--display-name <name>` | Optional human-readable model name. |
| `--device <kind>` | Optional device metadata: `cpu`, `gpu`, or `npu`. |
| `--execution-provider <provider>` | Optional ONNX Runtime execution provider metadata. When omitted, `genai_config.json` selects the provider. |
| `--context-length <tokens>` | Optional positive context length. |
| `--supports-tool-calling [true\|false]` | Tool-calling support metadata. Passing the flag without a value means `true`. If omitted in an interactive text terminal, a separate yes/no prompt asks whether the model supports tool calling. |
| `--supports-reasoning [true\|false]` | Reasoning support metadata. Passing the flag without a value means `true`. If omitted in an interactive text terminal, a separate yes/no prompt asks whether the model supports reasoning. |

Capability flags or prompt answers set the SDK integer metadata properties `supports_tool_calling` and `supports_reasoning` to `1` for `true` or `0` for `false`. Interactive text registration asks about tool calling, then reasoning, after task selection when needed; an explicit flag value skips its corresponding question. Each question offers a separate `No`/`Yes` picker: use the arrow keys to select and Enter to confirm, with `No` initially selected. Scripts, redirected input/output, and JSON mode never prompt; omitting either flag in these modes leaves that property unset, preserving SDK defaults rather than enabling the capability. These values describe the model's existing capabilities; they do not add tool-calling or reasoning support to a model.

Successful registration reports the canonical ID, derived alias, absolute folder, task, that files were not copied and the folder is retained, and a suitable next command. Chat, coding, and vision-language registrations suggest `foundry run <id>`; speech registrations suggest `foundry transcribe --model <id>`; embeddings registrations suggest `foundry model info <id>`.

The `coding` task uses the normal text-only chat workflow and is displayed as type `Chat`. Its registration task remains `coding`; it does not enable image/audio input or a separate code-completion API.

Registered models appear in normal model list/info commands. Compatible chat and speech models can be used by the corresponding inference commands. Registering `embeddings` task metadata does **not** make embeddings inference available through `foundry run`; it records the model's task only.

### `foundry model unregister <model>`

Remove an exact canonical ID or alias from the local catalog without deleting model files or original folders. A case-sensitive exact ID takes precedence over alias matching and removes only that registration; a case-insensitive alias removes all locally registered versions and variants in that alias group. Only `Local` variant rows are considered, and each canonical ID is removed once. Public Catalog entries are never unregistered.

```bash
foundry model unload my-model-generic-cpu:1
foundry model unregister my-model-generic-cpu:1
foundry model unregister my-model --yes
```

| Option | Description |
|---|---|
| `--yes`, `-y` | Confirm removal of every registration matched by an alias. Required for multi-registration removal in scripts, JSON mode, or noninteractive terminals. |

A loaded model must be unloaded before it can be unregistered. When an alias matches multiple registrations, an interactive text terminal shows the canonical IDs and asks for confirmation unless `--yes` is supplied. Declining leaves every registration unchanged. Scripts, redirected input/output, and JSON mode never prompt; use `--yes` or an exact ID. Successful removal reports the removed canonical IDs and confirms that files were preserved.

Before removing multiple registrations, the CLI checks that none of the matching Local IDs is loaded. If any is loaded or the check fails, nothing is removed. This preflight is not a transaction: concurrent loads or runtime/connection failures can still interrupt sequential removals. On failure or cancellation, the command stops, returns a nonzero exit code, and reports confirmed removed IDs, the failed ID whose removal was not confirmed, and IDs not attempted. Check `foundry model list --variants` before retrying the failed ID, since a lost response does not prove the registration remains. No rollback or file deletion is performed.

If a later Public Catalog update introduces the exact ID of an already-loaded Local model, ambiguous lookup also blocks unloading. Run `foundry server stop` first; this interrupts all other active sessions too. Then run `foundry model unregister <exact-local-id>` (not its alias), and re-register the original folder under a distinct name. Unregistration starts a fresh daemon as needed and targets only the Local registration, even when the Public Catalog still contains the same ID.

## Run and inference commands

### `foundry run [model]`

Run a model with automatic routing to chat or transcription. Chat and multimodal models start an interactive chat session. Speech models start an interactive transcription session.

```bash
foundry run
foundry run phi-4-mini
foundry run phi-4-mini --system "Answer briefly"
```

| Option | Description |
|---|---|
| `--system`, `-s <prompt>` | System prompt for chat models. |
| `--no-stream` | Render chat responses after completion instead of streaming tokens. |

`run` is interactive and does not support `--output json`. Chat-model runs add
neither a startup generation-diagnostics notice nor a usage or timing footer to
each response, including with `--verbose`. `/help` lists `/context` for
estimated context and meaningful last-turn outcomes; `/context details` adds
usage, timing, cumulative, and per-message data.

### `foundry chat [model]`

Start an interactive local chat session.

```bash
foundry chat
foundry chat phi-4-mini --temperature 0.2 --max-tokens 512
```

| Option | Description |
|---|---|
| `--system`, `-s <prompt>` | System prompt for the conversation. |
| `--no-stream` | Render each response after it completes instead of streaming tokens. |
| `--max-tokens`, `-m <count>` | Maximum generated tokens per turn. Must be greater than zero. |
| `--temperature`, `-t <value>` | Sampling temperature from `0.0` through `1.0`. |
| `--image <path>` | Attach a local image file to the first user turn. Requires a multimodal model. Repeatable. |

`chat` is interactive and does not support `--output json`. Chat sessions add
neither a startup generation-diagnostics notice nor a usage or timing footer to
each response, including with `--verbose`. `/help` lists `/context` for
estimated context and meaningful last-turn outcomes; `/context details` adds
usage, timing, cumulative, and per-message data.
Ctrl+V inserts clipboard text at the input cursor on Windows, macOS, and Linux.
macOS uses `pbpaste`; Linux uses `wl-paste`, `xclip`, or `xsel` when available.

### `foundry complete <model> <prompt>`

Generate one stateless text completion.

```bash
foundry complete phi-4-mini "Write a haiku about local AI"
foundry complete phi-4-mini "List three test cases" --max-tokens 300
foundry --output json complete phi-4-mini "Say hello"
```

| Option | Description |
|---|---|
| `--stream`, `-s` | Stream tokens as they arrive. By default, output is rendered once at the end. |
| `--max-tokens`, `-m <count>` | Maximum tokens to generate. Defaults to 500. |
| `--temperature`, `-t <value>` | Sampling temperature from `0.0` through `1.0`. |
| `--image <path>` | Attach a local image file to the prompt. Requires a multimodal model. Repeatable. |

Default text output renders the completed answer without generation usage,
finish, or timing diagnostics. `complete --verbose` adds exactly one compact
`Generation:` line to stderr after a successful text result. That line combines
authoritative terminal usage and finish metadata with client-observed TTFT,
elapsed time, and end-to-end output tokens/second. The rate is omitted without
an authoritative completion-token count or valid elapsed duration.

JSON adds optional `finishReason` and
`usage { promptTokens, completionTokens, totalTokens }` properties. Unavailable
metadata is omitted rather than emitted as `null`, zero, or an estimate. JSON
mode never emits the `Generation:` diagnostic line, including with `--verbose`.
Failures and cancellations do not emit it either. This applies only to
post-generation diagnostics; existing model setup, download, and daemon-startup
progress behavior is unchanged.

#### Image attachments

`foundry chat --image` and `foundry complete --image` accept local image files for multimodal (vision-capable) models. Repeat `--image` to attach several files:

```bash
foundry chat vision-model --image a.png --image b.png
foundry complete vision-model "Describe these." --image a.png --image b.png
```

`foundry chat` also accepts several paths after a single flag (`--image a.png b.png`). `foundry complete` takes one path per `--image` so the option never swallows the positional `<prompt>`; the prompt may appear before or after the images:

```bash
foundry complete vision-model --image a.png "What is this?"
foundry complete vision-model "What is this?" --image a.png
```

Supported formats: PNG, JPEG, WEBP (magic-byte sniffed; extension alone is not trusted).

Validation limits:
- Maximum 15 MB per image
- Maximum 40 MB total payload per request
- Maximum 6 images per request
- Maximum 8192×8192 pixel dimensions

Images are attached to the first user turn in `chat` or to the single prompt in `complete`. Use `foundry model list --type multimodal` to find vision-capable models.

If `--image` is used with a non-multimodal model, the command fails fast with a hint pointing to `foundry model list --type multimodal`.

#### Chat slash commands

Inside a `foundry chat` session, type `/help` to see available slash commands, argument syntax, and aliases. Key commands include:

- `/help` — Show all slash commands.
- `/exit` — End the chat session.
- `/clear` — Clear conversation history while keeping the system prompt. Resets the native session, Responses chaining, pending attachments, transport selection, sync cursor, and actual usage totals.
- `/history` — Show all recorded turns. Image attachments appear as `[image: filename.png]` markers.
- `/context` — Show estimated context-window usage, pending image attachments, and meaningful last-turn outcomes such as `Output limit reached.` Routine `stop` finishes and per-turn metrics are omitted.
- `/context details` — Add last-turn known usage and timing, cumulative `Session known usage`, and the per-message estimated-token table.
- `/image <path>` — (Multimodal models only.) Queue a local image (PNG, JPEG, WEBP) to be sent with the next user turn. On success, renders `📎 Attached <name> (<size>) — N pending`. Repeat to attach multiple images (up to 6 per turn). On non-multimodal models the command is not listed in `/help` and is rejected as unknown.
- `/add <path>` — Add file content to the next turn (text or code), including in established chat and Responses sessions. Multiple files are sent in insertion order, retained on generation errors or per-turn cancellation, and not resent after a successful turn.
- `/copy [n]` — Copy the last assistant response (or the nth response) to the clipboard.
- `/system <prompt>` — Set or update the system prompt and perform the same full conversation-state reset as `/clear`. The confirmation remains `System prompt updated.`; bare `/system` clears it.
- `/temperature <value>` — Set sampling temperature for subsequent turns.
- `/max-tokens <count>` — Set max tokens for subsequent turns.
- `/voice [model]` — Select a speech model for press-and-hold dictation (Windows and macOS).

The `/image` slash command validates files using the same rules as `--image`. The pending queue is preserved on per-turn Ctrl+C and on errors, so you can retry without re-typing `/image`. The queue is cleared on successful submission, `/clear`, or when the model rejects the attachment.

Once a chat session sends an image, all subsequent turns—including text-only follow-ups—go through the Responses API transport so the model retains image context. The CLI announces this switch once with `Switched to Responses transport to preserve image context — use /clear to reset.` Either `/clear` or `/system` starts a fresh standard chat-completions context.

In `chat`, `run`, and interactive `transcribe`, Ctrl+C cancels an active generation or transcription post-processing request and returns to the session prompt. Ctrl+C while idle exits the session; `/exit` and `/quit` also exit chat. One-shot `complete` and `transcribe --file` retain normal command cancellation.

###

### `foundry embed <model> [text...]`

Generate local embedding vectors using an embedding model from the catalog.
The command downloads and loads the selected variant when needed.

```powershell
foundry model list --type embedding
foundry embed <embedding-model> "Hello world"
foundry embed <embedding-model> "First document" "Second document" --output json
foundry embed <embedding-model> --file .\document.txt --output json
Get-Content -Raw .\document.txt | foundry embed <embedding-model> --stdin --output json
foundry embed <embedding-model> --file .\documents.jsonl --input-format jsonl --normalize l2 --output json
foundry model list --type embedding --variants
foundry embed <embedding-model> "Hello" --execution-provider "<descriptor>" --output json
```

| Input | Meaning |
|---|---|
| `text...` | One or more text arguments; quote each batch member separately. |
| `--file`, `-f <path>` | Read a UTF-8 file; whole document by default. |
| `--stdin` | Read redirected standard input; whole document by default. |

| Option | Description |
|---|---|
| `--input-format text\|jsonl` | Default `text`: preserve the whole file/stdin document. `jsonl`: one JSON string per nonblank record; file/stdin only. |
| `--normalize none\|l2` | Default `none`: preserve raw vectors. `l2`: normalize each vector using a double-precision norm, returning float vectors without changing backend results. |
| `--execution-provider <descriptor>` | Match a catalog execution-provider descriptor case-insensitively and select an existing embedding variant. No runtime override. |

Choose exactly one input source. Empty or whitespace-only inputs are rejected.
`--stdin` without a pipe or redirection fails instead of opening an interactive
reader. Unknown option-like text before `--` is rejected; use `--` before
positional text that starts with a hyphen. Files must contain valid UTF-8
(an optional UTF-8 BOM is accepted); invalid bytes fail before model operations.
The model argument is required; non-embedding models fail before download/load.
Model resolution never prompts in either output mode, including with
`--execution-provider`; spelling suggestions are returned in the error hint.

Example JSONL file (two inputs; the second contains a decoded newline):

```jsonl
"First document"
"Second document with an embedded\nnewline"
```

Blank physical records are ignored. Every nonblank record must contain exactly
one JSON string; malformed JSON, objects, arrays, numbers, booleans, null,
empty strings, and decoded whitespace-only strings are rejected. An empty batch
also fails. All records are validated before catalog access, download, or load.
JSONL limits are 4,194,304 UTF-16 characters for the entire encoded document
(including separators), 1,048,576 per physical record (excluding its separator),
and 4,096 nonblank string records. Exceeding a limit returns `INVALID_ARGUMENT`;
reads honor cancellation. LF, CRLF, and CR record separators are accepted.
Model context, batch, and IPC transport limits may be lower.

Use `model list --type embedding --variants` to discover descriptor names and
variant IDs; names are not a fixed CLI enum. With an alias, exactly one matching
embedding variant in the same catalog source must exist. Multiple matching
variants are ambiguous even if one is the default. With an exact or bare variant
ID, the resolved variant must itself match; it never switches to a sibling.
Blank, unknown, incompatible, non-embedding, or ambiguous provider requests
return `INVALID_ARGUMENT` before download/load or inference.

Both output modes emit the full vectors, model variant ID, and token usage as
JSON, without rounding or truncation. `--output json` additionally suppresses
download/startup progress for automation. Vectors preserve input order; file and
stdin inputs are not split into lines or chunks unless JSONL is explicitly
requested. `--normalize l2` fails with `INTERNAL_ERROR` on a zero-norm vector
without emitting a partial success; raw mode permits zero vectors.
Normalization does not change model IDs, vector dimensions, or SDK token usage.
SDK 2.5.0 offers no typed embedding pooling or requested output-dimension control;
no pooling/dimension flags or speculative `AdditionalOptions` keys are exposed.
This command does not add an HTTP endpoint or route embedding models through
`foundry run`.

### `foundry rank <model>`

Rank candidate answers with a `ranking` CLM model. Flag mode requires one
or more `--answer`; `--question`, `--context <json>`, and
`--temperature <number>` are optional.

```powershell
foundry rank <clm-model> --question "Which response is best?" `
  --answer "First response" --answer "Second response"
foundry rank <clm-model> --file .\ranking.json --output json
Get-Content -Raw .\ranking.json | foundry rank <clm-model> --stdin
```

The JSON request contains `context`, `question`, `answers`, and `temperature`;
it must omit `model`. Ranking temperature must be greater than `0` and at most
`100`. `--temperature` may accompany `--file` or `--stdin` and overrides the
temperature in the JSON request. Text output shows rank, candidate, and
probability.
Structured JSON in context and state supports at most 60 nested levels;
question criteria and instructions support at most 59 because they sit beneath
an additional `questions.<id>` wrapper. Integer literals must fit in a signed
64-bit value. These limits account for the complete CLI-to-daemon and typed SDK
request envelopes, so accepted input remains serializable before model
preparation.

### `foundry decide <model>`

Run KEV typed decisions with a `decision` model:

```powershell
foundry decide <kev-model> --state '{"ticket":42}' `
  --noul "escalate=Escalate this ticket?" `
  --choice 'team={"sales":"Sales","support":"Support"}' `
  --score 'priority=["low","medium","high"]'
foundry decide <kev-model> --file .\decision.json --output json
```

`--noul`, `--choice`, and `--score` are repeatable and question IDs must be
unique. Choice criteria are non-empty JSON objects; score criteria are
non-empty JSON arrays. Decision temperature is fixed at `1.0`.
`--temperature 1.0` may accompany `--file` or `--stdin` and overrides a
temperature in the JSON request.
non-empty JSON arrays. Exactly one of flag mode, `--file`, or `--stdin` is
allowed. Both predictive commands validate the complete input before catalog
access, resolve noninteractively, enforce model type, and download/load the
canonical variant when needed. JSON output uses camelCase typed DTOs; text
output escapes candidate, question, and answer content.

### `foundry index`

Build a small, local text/Markdown collection and retrieve relevant passages.
This is semantic retrieval, not chat or generated answers.

```powershell
foundry index create docs --source .\docs --model <embedding-model>
foundry index search docs "How do I configure GPU support?" --top 5
foundry index update docs
foundry index update docs --prune
foundry index update docs --dry-run --prune
foundry index rebuild docs --chunk-bytes 2048 --overlap-bytes 256
foundry index search docs "GPU setup" --path guides --min-score 0.6
foundry index --index-dir .\collections search docs "GPU setup" --output json
```

`<name>` is a user-chosen index name: `docs` above is an example, not a
subcommand or reserved keyword. It is independent of `--source`, which selects
the file or directory to index. `--path guides` searches its `guides` subtree,
if present. The last example uses a different storage directory; first create
the index there with the same `--index-dir`.
Put a literal hyphen-prefixed search query after `--`, for example
`foundry index search docs -- --flag`; otherwise it is rejected as an unknown option.

| Command / option | Meaning |
|---|---|
| `create <name> --source <path> --model <model>` | Create from a UTF-8 `.txt`, `.md`, or `.markdown` file or recursive directory. Never overwrites an existing index. The model is required in both output modes. |
| `search <name> <query> --top <count>` | Return passages ranked by exact cosine similarity, with paths and inclusive line ranges. Default top count is 5; allowed range is 1-100. |
| `update <name>` | Refresh changed/new files from the saved absolute source using the saved exact model and prefixes. Unchanged files are not re-embedded and need no daemon connection. |
| `update <name> --prune` | Also remove files that are missing, ignored, hidden, or otherwise excluded. Without this flag those old passages remain searchable and are reported as missing. |
| `update <name> --dry-run` | Report added, changed, unchanged, missing/excluded files and planned embedding work without inference or changing the index. Combine with `--prune` to preview removals. |
| `rebuild <name>` | Re-embed all currently selected source files and atomically replace the collection. Missing/excluded files are removed. Failed rebuilds preserve the old collection. |
| `--index-dir <directory>` | Storage directory for every index command, before or after the subcommand. Default: `.foundry\indexes` relative to the current working directory. |
| `create ... --document-prefix <text>` | Saved prefix prepended to every document passage before embedding. Default: empty. |
| `create ... --query-prefix <text>` | Saved prefix prepended to search queries. Default: empty. |
| `create ... --chunk-bytes <count>` | Saved UTF-8 input budget, including prefixes. Default: 1024; allowed range: 4-65536. At least 4 bytes must remain after either prefix. |
| `create ... --overlap-bytes <count>` | Saved maximum passage overlap, rounded down to whole Unicode characters. Default: 0; must be smaller than the document input budget after its prefix. |
| `create ... --include <glob> --exclude <glob>` | Saved, repeatable, case-sensitive relative-path filters. Exclusions win. These cannot bypass hidden/link/Git-ignore protections. |
| `rebuild ... --chunk-bytes ... --overlap-bytes ... --include ... --exclude ...` | Replace supplied settings and retain omitted settings. `--clear-filters` clears saved include/exclude lists before any supplied replacements. |
| `rebuild ... --model <model> --document-prefix <text> --query-prefix <text>` | Optionally replace the model or prefixes while rebuilding every vector. Omitted values reuse the saved settings; prefixes are never guessed. |
| `create/rebuild ... --execution-provider <descriptor>` | Select an existing embedding variant using the same rules as `embed`; persist its exact ID. To change providers on rebuild, pass `--model` with an alias. Exact/bare variant IDs cannot be silently retargeted. |
| `create/update/rebuild ... --batch-size <count>` | Per-invocation maximum passages per CLI-to-daemon embedding request, default 8, range 1-128. Batches also target 16 KiB of UTF-8 input; a larger passage is sent alone. The SDK processes each input separately; this is not a native model batch-size setting. |
| `search ... --min-score <score>` | Inclusive cosine threshold, a finite value from -1 to 1. No threshold by default. Scores are model-dependent, not confidence percentages. |
| `search ... --path <relative-path>` | Restrict retrieval to one case-sensitive source file or subtree. No glob syntax; `.` selects all paths. No inference if the selected subtree has no passages. |

Names start with an ASCII letter/digit and contain only ASCII letters, digits,
`-`, or `_`, up to 100 characters. Each collection is stored as `<name>.json`.
The JSON contains **unencrypted source passages and vectors**: protect it as you
would the source files. On Unix, new index and temporary files are owner-only
(`0600`); updates and rebuilds retain the existing index's Unix permissions.
On Windows, new index and temporary files have a protected, current-user-only
access-control list from creation, including temporary files left by an interrupted
process. Replacement preserves the destination's Windows access-control metadata.
`.foundry/indexes/` is ignored in this repository;
add it to your own project's ignore rules as appropriate. A small `.lock`
sidecar coordinates concurrent operations; do not delete it while an operation
is running. Failed updates/cancellation leave the previous committed index intact.
Rebuild requires at least one non-empty selected source file and preserves the
old collection otherwise; use `update --prune` to intentionally empty a collection.

Directory scans skip dot-prefixed/hidden entries, symbolic links/reparse points,
and unsupported extensions. Explicit link sources and link ancestors are
rejected. Inside a Git working tree, Git must be installed: its standard ignore
rules are evaluated with `git check-ignore --no-index`, including for tracked
files. Outside Git working trees, Git ignore files are not evaluated. Skipped
entries are counted in the summary. Invalid UTF-8, binary NUL content, unreadable
files, or oversized inputs fail the operation rather than creating a partial
index. A missing source directory never triggers mass pruning.

Passages default to a deterministic **1,024 UTF-8-byte input budget**, including any
document prefix, preferring line boundaries and preserving Unicode characters.
Configure chunk size and overlap on creation or explicit rebuild; updates reuse
the persisted settings. Overlap preserves boundary context but increases storage
and embedding work and can produce overlapping search results.
CRLF/CR newlines are normalized to LF; trailing passage newlines are removed.
This is not a tokenizer or a guarantee of a model's context limit: model
rejections are surfaced, never silently truncated. Queries including their saved
prefix have the same byte limit; each prefix may use at most 256 UTF-8 bytes.
Choose the correct query/document prefixes from the model's documentation
(for example `--document-prefix "passage: " --query-prefix "query: "` for a model
that requires those exact prefixes). No prefixes are guessed automatically.

This initial implementation targets small collections: 4 MiB per source file,
32 MiB of total selected source content per scan,
10,000 source files/passages, and 128 MiB per saved JSON index. Search loads the
collection and scans its vectors exactly; it is not an approximate-nearest-neighbor
database. Model identity and vector dimensions are pinned; a different model or
configuration requires an explicit rebuild or a new index. Search does not require the original source
files to still exist. Use an absolute `--index-dir` when accessing the same
collection from a different working directory.

Filter globs use `/` or `\` separators: `*` and `?` match within one path segment,
`**` matches across segments, and `**/` also matches the root directory. A glob
without separators, such as `*.md`, matches basenames at any depth. Quote globs
to avoid shell expansion. Up to 32 include and 32 exclude patterns are allowed,
each at most 512 characters; absolute paths and `.`/`..` segments are rejected.
For example, `--include "**/*.md" --exclude "**/private/**"` indexes only matching
Markdown files that also pass the normal scan protections. Excluded files are
filtered before reading their content or charging the selected-source byte budget.
Whole-subtree exclusions such as `private/**` also skip entering the excluded
directories; narrower exclusions still allow traversal to selected descendants.

Embedding batches span files and preserve passage order; errors do not commit a
partial collection. Exact search retains only the best `--top` candidates in
memory rather than sorting every passage. Unchanged updates do not rewrite the
index. New writes use an updated storage format; this CLI reads legacy indexes
with their original 1024-byte, zero-overlap, unfiltered settings, but older CLIs
reject the updated format instead of silently discarding its settings.

Text mode shows model preparation and download progress when needed, followed by
indexing progress, a build/update summary, or readable search passages.
`--output json` produces exactly one typed response without progress chatter.
Both modes download/load the embedding model only when inference is needed.
Indexes are processed and stored locally; initial model/runtime downloads can
require network access.

### `foundry transcribe`

Start an interactive local speech transcription session, or transcribe a single audio file in one shot with `--file`.

```bash
foundry transcribe
foundry transcribe --model whisper-medium --language en
foundry transcribe --model whisper-medium --file ./meeting.wav
foundry transcribe --model whisper-medium --file ./meeting.wav --output json
```

| Option | Description |
|---|---|
| `--model`, `-m <model>` | Speech model alias, variant id, or model id. Required with `--file`; otherwise omit to choose from an interactive picker. |
| `--language`, `-l <code>` | Optional language hint, for example `en`. |
| `--file`, `-f <path>` | Transcribe a local audio file in one shot and exit (non-interactive). Required for use with `--output json`. |

Without `--file`, `transcribe` is interactive and does not support `--output json`. With `--file`, `--model` is required so the command remains non-interactive; both text (default) and JSON output modes are supported. See `docs/JSON-API-REFERENCE.md` for the JSON response shape.

Live-streaming-only speech models cannot transcribe files. Passing `--file` against a live-only model returns `INVALID_ARGUMENT` with a hint to either omit `--file` (to record from the microphone) or pick a speech model that supports offline (file-based) transcription. The same capability check also hides the `/add` slash command inside interactive sessions on live-only models.

Inside an interactive session, audio files can be transcribed with `/add <path>` on every platform (file-mode models only). Live microphone recording (the `/record`, `/stop`, and press-and-hold flows, plus `chat`'s `/voice` mode) is supported on Windows and macOS; on Linux these slash commands are not registered and do not appear in `/help`. On macOS, the first recording triggers a system microphone-permission prompt (grant access in System Settings → Privacy & Security → Microphone). See [Platform matrix](#platform-matrix).

## Platform matrix

The CLI ships the same top-level commands on every supported platform. A small number of in-session affordances (such as slash commands inside `chat` or `transcribe`) are platform-specific today; the table below is the authoritative list.

| Feature | Windows | macOS | Linux |
|---|:---:|:---:|:---:|
| Model catalog, download, load/unload, cache | ✅ | ✅ | ✅ |
| `chat`, `complete`, `run` (text/chat models) | ✅ | ✅ | ✅ |
| `chat`, `complete`, `run` (multimodal/vision models with `--image` or `/image`) | ✅ | ✅ | ✅ |
| `transcribe` audio-file input (`/add <path>`) | ✅ | ✅ | ✅ |
| `transcribe` live microphone recording | ✅ | ✅ | ❌ |
| `chat /voice` press-and-hold voice input | ✅ | ✅ | ❌ |
| `server` lifecycle and HTTP service | ✅ | ✅ | ✅ |
| `status`, `report`, `config`, `cache` | ✅ | ✅ | ✅ |
| Clipboard (`/copy`, `status --copy`, `report --copy`) | ✅ (`clip.exe`) | ✅ (`pbcopy`) | ✅ when `wl-copy`, `xclip`, or `xsel` is installed |
| Execution-provider download and registration | Determined by the Foundry Local SDK on first run | Determined by the Foundry Local SDK on first run | Determined by the Foundry Local SDK on first run |

Where an in-session feature is unavailable, the CLI either hides that slash-command affordance entirely (e.g., `/voice` and `/record` are not registered on Linux) or returns a uniform `FoundryException` error envelope with platform-neutral wording. Error messages and hints do not name any specific operating system.

The Windows CLI uses the unified Foundry Local SDK 2.2.1 managed and runtime packages for both x64 and arm64, including Windows AI Machine Learning 2.4.89.

## Server commands

### `foundry server`

Start, stop, restart, inspect, and troubleshoot the local Foundry daemon.

### `foundry server start`

Start the Foundry daemon and OpenAI-compatible local service.

```bash
foundry server start
foundry server start --port 5273
foundry server start --idle-timeout 30
```

| Option | Description |
|---|---|
| `--port`, `-p <port>` | TCP port for the local service. Use `0` for an OS-assigned port; omit to use configuration. |
| `--idle-timeout <minutes>` | Stop after this many minutes with no CLI requests in flight. Use `0` to disable or omit to use configuration (disabled by default). |

**Known limitation:** Requests sent directly to the OpenAI-compatible HTTP endpoint do not count toward
CLI idle activity. Keep idle shutdown disabled if the daemon serves direct HTTP traffic; otherwise it can
shut down during an active HTTP request.

Startup can continue after a failed SDK execution-provider registration result only when at least one failed or still-unregistered provider is identified and every such name is nonblank and exactly matches a requested provider. This fallback applies to any requested execution provider. The daemon logs a warning with the SDK status and unavailable providers and continues with any providers still available; inspect `foundry server logs` for diagnostics.

Unknown or unrequested names, global failures without attributable provider names, and a reported success with requested providers still missing remain startup failures. Cancellation and thrown SDK exceptions do not use this fallback. It does not recover native process crashes.

### `foundry server stop`

Stop the Foundry daemon.

```bash
foundry server stop
```

The command waits for the discovered daemon process to disappear before
reporting success. If the process remains present after 30 seconds, the command
fails and warns that native or GPU resources may still be bound instead of
reporting a successful stop.
When a daemon receives shutdown, the command also waits for IPC and discovery
to disappear, so stale discovery cannot hide a replacement that is still stopping.

### `foundry server restart`

Stop the Foundry daemon if it is running, then start it again.

```bash
foundry server restart
foundry server restart --port 5273
foundry server restart --idle-timeout 30
```

| Option | Description |
|---|---|
| `--port`, `-p <port>` | TCP port for the local service. Use `0` for an OS-assigned port; omit to use configuration. |
| `--idle-timeout <minutes>` | Same CLI-only idle timeout as [`foundry server start`](#foundry-server-start). |

### `foundry server status`

Show daemon state, URLs, PID, uptime, and log location.

Text output labels the OpenAI-compatible base URLs separately: `Public Catalog API` uses `/v1/`, while `Local Catalog (BYOM) API` uses `/catalogs/local/v1/`. Startup output shows the same endpoints. For example, a server bound to `http://127.0.0.1:55796` serves registered local models at `http://127.0.0.1:55796/catalogs/local/v1/`. JSON `webUrls` remain the bound service roots.

```bash
foundry server status
foundry --output json server status
```

### `foundry server logs`

Show or follow daemon and SDK log lines.

The daemon's own file logging is best effort. If a log file can't be opened or written, affected log lines may be missing, but the logging failure does not block operations such as `foundry server stop`.

```bash
foundry server logs
foundry server logs --lines 200
foundry server logs --follow
```

| Option | Description |
|---|---|
| `--lines`, `-n <n>` | Number of recent lines to show. Defaults to 50 and must be greater than zero. |
| `--follow`, `-f` | Stream new log lines as they are appended, including after the daemon rotates its log at UTC midnight. |

`server logs` streams raw text and does not support `--output json`.
The daemon and SDK write logs under `$FOUNDRYLOCAL_HOME/logs` (default
`~/.foundry/logs`). The command still recognizes legacy logs from
`daemon.json` and `$FOUNDRY_HOME/logs`. A live daemon's discovered log
directory takes precedence over a stale or unrelated location. For each SDK
log category, the command prefers the newest file beside the selected daemon
log. If that category is missing there or no daemon log exists, it uses the
newest matching file across the configured and legacy log directories.
If the file is cleared or shortened during the initial read, the command retries
from its new length up to twice. Repeated truncation beyond that limit is reported
as a read error.

## Cache commands

### `foundry cache`

Inspect models available on disk and manage downloaded cache entries.

### `foundry cache list`

List models available on disk from both the Public and Local catalogs, including registered BYOM models in the standard and `--variants` views. The `Source` column distinguishes downloaded Public models from Local registrations; JSON rows expose `source`. Only cached variants are included, filtering before `--limit`. With `--verbose`, Local paths refer to the original registered folders, not copies in the download cache. Listing does not make Local registrations removable with `cache remove`; use `model unregister` instead.

Aliases: `foundry cache ls`

```bash
foundry cache list
foundry cache list --variants --verbose
```

Options match `model list`: `--device`, `--type`, `--search`, `--limit`, `--verbose`, and `--variants`.

### `foundry cache location`

Show the active model cache directory.

```bash
foundry cache location
foundry --output json cache location
```

### `foundry cache cd <path>`

Set the model cache directory.

```bash
foundry cache cd D:\Models\Foundry
foundry cache cd D:\Models\Foundry --force
```

| Option | Description |
|---|---|
| `--force`, `-f` | Apply without an interactive restart confirmation. |

### `foundry cache remove [model]`

Remove one cached model, or all cached Public Catalog models when no model is supplied. Bulk removal excludes local registrations and preserves their assets. Use `foundry model unregister <model>` to remove a local registration.
With `--output json`, bulk removal requires `--force`.

Aliases: `foundry cache rm`, `foundry cache clear`

```bash
foundry cache remove phi-4-mini
foundry cache remove --force
```

| Option | Description |
|---|---|
| `--force`, `-f` | Remove without confirmation. |

## Configuration commands

### `foundry config`

View and edit persistent Foundry CLI settings.

### `foundry config show`

Show all configuration values and their sources.

```bash
foundry config show
foundry --output json config show
```

### `foundry config set <key> <value>`

Persist a configuration value.

```bash
foundry config set port 5273 --force
foundry config set cache-directory D:\Models\Foundry
foundry config set idle-timeout-minutes 30
```

| Option | Description |
|---|---|
| `--force`, `-f` | Apply daemon-affecting changes without an interactive restart confirmation. |

Supported keys are `port`, `cache-directory`, and `idle-timeout-minutes`.

`idle-timeout-minutes` counts only CLI requests. Leave it disabled when serving direct HTTP traffic,
because an idle shutdown can interrupt an active HTTP request.

### `foundry config reset [key]`

Reset one configuration key, or all keys when `key` is omitted.
With `--output json`, resetting all keys requires `--force`.

```bash
foundry config reset port
foundry config reset --force
```

| Option | Description |
|---|---|
| `--force`, `-f` | Reset without confirmation. |

## Diagnostics commands

### `foundry status`

Show system, service, model, and connectivity diagnostics. The service section
distinguishes SDK and runtime package versions from native runtime versions.
Native versions appear only when the daemon supplies native version evidence.

```bash
foundry status
foundry status --copy
foundry --output json status
```

| Option | Description |
|---|---|
| `--copy`, `--clipboard` | Copy diagnostics to the clipboard as Markdown. |

### `foundry report`

Preview a Markdown diagnostics summary for a public issue. It omits local
paths, daemon endpoints, raw warnings, and failure details. Review the report
before sharing it.

```bash
foundry report
foundry report --copy --open
foundry --output json report
```

`--copy` copies the summary to the clipboard. `--open` opens the GitHub issue
form without putting any diagnostics in its URL. Paste the report only when
you are ready to share it.
