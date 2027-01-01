<div align="center">

# Foundry Local CLI

**Run generative AI models on your own hardware — from one fast, friendly terminal.**

`foundry` is a command-line interface for [Microsoft Foundry Local](https://github.com/microsoft/Foundry-Local). Browse the catalog, find models that fit your hardware, download them, and run inference on your device.

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Native AOT](https://img.shields.io/badge/Native-AOT-purple)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Platforms](https://img.shields.io/badge/platforms-Windows%20%7C%20macOS%20%7C%20Linux-blue)]()
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![PRs Welcome](https://img.shields.io/badge/PRs-welcome-brightgreen.svg)](#contributing)

</div>

---

## Highlights

- **Zero-config, zero-SDK.** One install, one command, one model running locally — no Python venv, no Docker, no `dotnet tool` shim.
- **Hardware-aware listings.** The catalog shows model size and CPU / GPU / NPU targets so you pick something that actually runs on your box.
- **On-device inference.** Models run through a local daemon. Catalog refreshes and model or execution-provider downloads use the network, and Foundry Local may send usage telemetry. See the [privacy statement](../sdk/cpp/docs/Privacy.md).
- **Multimodal-ready.** Chat with vision models, transcribe audio, complete prompts — all from the same CLI.
- **Scriptable.** `--output json` on read commands, with a documented schema in [`docs/JSON-API-REFERENCE.md`](docs/JSON-API-REFERENCE.md).
- **Native AOT.** The distribution includes the public `foundry` executable, its private daemon, and native runtime libraries. No separate .NET installation is needed.
- **Forgiving UX.** Did-you-mean suggestions for typos, fuzzy model matching, clear errors with actionable hints.

---

## Install

The [Foundry Local preview download](../README.md#-cli) is version 0.11.0; it does not include all the features documented here. To use the version in this checkout, [build from source](#build-from-source). The source version is set in [`Directory.Build.props`](Directory.Build.props). CI only runs tests.

| Platform | Architectures | Format |
|---|---|---|
| Windows | x64, arm64 | `.msix` |
| macOS | arm64 (Apple Silicon) | `.pkg` |
| Linux | x64, arm64 | `.tar.gz` (with `install.sh`) |

See [`packaging/PACKAGING.md`](packaging/PACKAGING.md) for per-platform install and uninstall commands. Want a fresh build instead? Jump to [Build from source](#build-from-source).

**CUDA prerequisites:** Install compatible CUDA and cuDNN runtimes separately
(Windows x64 with the bundled SDK: CUDA 12 and cuDNN 9). Add their runtime DLL
directories to `PATH` on Windows, or configure `LD_LIBRARY_PATH` on Linux, before
starting the daemon. The CLI registers CUDA runtime directories from Windows
`PATH` with the DLL loader; it does not download CUDA or cuDNN. After changing
these paths, run `foundry server restart`.

---

## Getting started

A complete first-run walkthrough — from "what's available?" to chatting with a model.

### 1. Verify the install

```bash
foundry --version
foundry status      # quick system + daemon health check
```

### 2. Find a model that fits your machine

The catalog is ranked by hardware compatibility. The `Device` column tells you whether a variant runs on CPU, GPU, or NPU.

```bash
# Browse everything
foundry model list

# Narrow to small chat models that run on CPU
foundry model list --type chat --device cpu --limit 10

# Search by name or alias
foundry model list --search qwen

# Show every per-device variant (not just the best one for your box)
foundry model list --variants -v
```

Want all the metadata for one model?

```bash
foundry model info qwen2.5-0.5b
```

### 3. Download and load it

```bash
foundry model download qwen2.5-0.5b   # pulls the model; CUDA runtimes are installed separately
foundry model load     qwen2.5-0.5b   # loads it into the running daemon
```

The model argument accepts an alias (`qwen2.5-0.5b`), a full variant id (e.g. `qwen2.5-0.5b-instruct-cuda-gpu:1`), or any unique substring. When more than one model matches, the CLI prompts you to pick.

### 4. Chat with it

```bash
foundry chat qwen2.5-0.5b
```

Inside the chat session you get a REPL with conversation history and slash commands:

```text
> /help              # list slash commands
> /system <prompt>   # set or replace the system prompt
> /clear             # reset the conversation
> /image ./photo.png # attach an image (multimodal models)
> /voice             # dictate your next message via mic
> /exit              # leave the session
```

Prefer one-shot, scriptable completions?

```bash
foundry complete qwen2.5-0.5b "Write a haiku about local-first AI."
```

### 5. Try a vision model

```bash
foundry model list --type multimodal
foundry model download <vision-model>
foundry model load     <vision-model>

# In a chat session
foundry chat <vision-model>
> /image ./diagram.png
> What do you see in this diagram?

# Or one-shot
foundry complete <vision-model> --image ./diagram.png "Explain this diagram."
```

`--image` is repeatable. Supported formats: PNG, JPEG, WEBP. Limits: 15 MB per image, 40 MB total, 6 images per request.

### 6. Transcribe audio

```bash
foundry model list --type speech
foundry model download <speech-model>

# Interactive: pick a file or record from the mic
foundry transcribe --model <speech-model>
```

### 7. Generate embeddings

```powershell
foundry model list --type embedding
foundry embed <embedding-model> "First document" "Second document" --output json
foundry embed <embedding-model> --file .\document.txt --output json
Get-Content -Raw .\document.txt | foundry embed <embedding-model> --stdin --output json
foundry embed <embedding-model> --file .\documents.jsonl --input-format jsonl --normalize l2 --output json
foundry model list --type embedding --variants
foundry embed <embedding-model> "Hello" --execution-provider "<descriptor>" --output json
```

Rank CLM candidates or ask KEV typed questions locally:

```powershell
foundry rank <clm-model> --question "Best response?" --answer "First" --answer "Second"
foundry decide <kev-model> --state '{"ticket":42}' --noul "escalate=Escalate this ticket?" `
  --choice 'team={"sales":"Sales","support":"Support"}' `
  --score 'priority=["low","medium","high"]'
```

Both commands also accept a complete session-bound request object through
`--file <path>` or redirected `--stdin`; omit `model` from that JSON.

Each quoted argument is a separate batch input. Files and redirected stdin are
read as one complete text input by default (`--input-format text`). JSONL accepts
one JSON string per nonblank file/stdin record, preserving escaped newlines;
it cannot be used with positional texts. Invalid or decoded-blank records fail
before model operations. JSONL reads are bounded; see the
[CLI reference](docs/CLI-REFERENCE.md#foundry-embed-model-text).
Vectors stay raw by default (`--normalize none`); `l2` uses double-precision
norms and rejects zero-norm vectors without changing backend results.
`--execution-provider` matches a discovered descriptor case-insensitively and
selects a unique existing embedding variant of an alias, not a runtime override.
Explicit variant IDs never retarget to siblings. Unknown, incompatible, or
ambiguous requests fail before download/load. Models are downloaded and loaded
automatically when needed. SDK 2.5.0 has no typed embedding pooling or requested
output-dimension controls; neither is exposed.

### 8. Search your documents locally

```powershell
foundry index create docs --source .\docs --model <embedding-model>
foundry index search docs "How do I configure GPU support?"
foundry index update docs
foundry index update docs --dry-run --prune
foundry index search docs "GPU setup" --path guides --min-score 0.6
foundry index rebuild docs --chunk-bytes 2048 --overlap-bytes 256
```

`docs` is a user-chosen index name, not a command or reserved keyword.
`--source .\docs` is the directory to index; `--path guides` searches only its
`guides` subtree, if present.

Indexes contain UTF-8 text/Markdown passages, source locations, and vectors in
local `.foundry\indexes` JSON files. Search returns relevant passages, not a
generated answer. Updates reuse unchanged files; use `--prune` to remove missing
or newly excluded files. Chunk size/overlap and include/exclude filters are saved;
use explicit `rebuild` to replace settings and atomically re-embed current sources.
Embedding batches are bounded and configurable with `--batch-size`.
See [index commands](docs/CLI-REFERENCE.md#foundry-index)
for limits, ignore behavior, and model-specific query/document prefixes.

### 9. Clean up when you're done

```bash
foundry model unload qwen2.5-0.5b   # free GPU/RAM
foundry cache list                  # see what's on disk
foundry cache remove qwen2.5-0.5b   # reclaim space
foundry server stop                 # shut down the daemon
```

---

## Commands at a glance

| Command | What it does |
|---|---|
| `foundry model list` (`ls`) | List catalog models. Filters: `--type`, `--device`, `--cached`, `--loaded`, `--search`, `--limit`. `--variants` shows per-variant rows; `-v` adds detail columns. |
| `foundry model info <model>` | Detailed view of a model and all its hardware variants. |
| `foundry model download <model>` | Pull a model (and its execution-provider deps) into the local cache. `--force` re-downloads. |
| `foundry model load <model>` | Load a downloaded model into the running daemon. |
| `foundry model unload <model>` | Free a loaded model from the daemon. |
| `foundry model register <path> <model-id> --task <task>` | Register caller-owned model assets in the local catalog without copying them. |
| `foundry model unregister <model>` | Remove a local registration without deleting its model assets. |
| `foundry chat <model>` | Interactive chat REPL with conversation history, slash commands, and optional `/voice` dictation. |
| `foundry complete <model> <prompt>` | One-shot, scriptable text completion (no history). |
| `foundry embed <model> [text...]` | Generate ordered embedding vectors from text arguments, `--file`, or `--stdin`. |
| `foundry rank <model>` | Rank CLM candidates from flags or a JSON request. |
| `foundry decide <model>` | Run KEV noul, choice, and score questions from flags or a JSON request. |
| `foundry index create\|search\|update\|rebuild <name>` | Build, search, incrementally refresh, or explicitly rebuild a local text/Markdown collection. |
| `foundry transcribe --model <model>` | Interactive speech-to-text with file and microphone flows. |
| `foundry run <model>` | Smart router — dispatches to `chat` for text models and `transcribe` for speech models. |
| `foundry server start\|stop\|restart\|status\|logs` | Manage the local Foundry daemon. |
| `foundry cache list\|location\|cd\|remove` (`ls`, `rm`, `clear`) | Inspect and prune the local model cache. |
| `foundry config show\|set\|reset` | Read and edit persistent CLI configuration. |
| `foundry status` | System diagnostics — versions, devices, daemon state, cache. |
| `foundry report` | Preview a sanitized diagnostics summary. Use `--copy` to copy it and `--open` to open GitHub without attaching it. |

**Global flags:** `--output, -o text|json` · `--help` · `--version`

Run `foundry <command> --help` for the full option list, or see [`docs/CLI-REFERENCE.md`](docs/CLI-REFERENCE.md).

---

## Friendly by default

Forgiving parsing, clear errors, helpful hints:

```text
$ foundry mdoel list
Error: Unknown command 'mdoel'.
  Did you mean 'model'?
```

```text
$ foundry model list --type cht
Error: --type must be one of: chat, speech, embedding, multimodal (got 'cht').
```

## Machine-readable when you need it

Read commands speak JSON. Pipe straight into `jq`, PowerShell, or your favorite scripting language:

```bash
foundry -o json model list --type chat | jq '.models[].alias'
foundry -o json model info qwen2.5-0.5b
foundry -o json status
```

JSON schemas are documented in [`docs/JSON-API-REFERENCE.md`](docs/JSON-API-REFERENCE.md).

---

## Architecture

`foundry` ships as a public CLI plus a private daemon (`foundrylocald`). The daemon owns the SDK, GPU/NPU runtimes, and model lifetime; the CLI is a thin, fast client that talks to it over local IPC.

```mermaid
flowchart LR
    User([You]) -->|commands| CLI[foundry<br/>Native AOT binary]
    CLI -->|local IPC| Daemon[foundrylocald<br/>private daemon]
    Daemon --> SDK[Microsoft.AI.Foundry.Local SDK]
    SDK --> ORT[ONNX Runtime / WinML]
    ORT --> HW[CPU · GPU · NPU]
    Daemon --> Cache[(~/.foundry<br/>model cache)]
```

- **Native AOT** publish — no .NET runtime install, no warm-up tax. Cold-start is fast enough for shell completion.
- **Lazy daemon** — the CLI only spawns `foundrylocald` for SDK-backed operations. `--help`, `--version`, and config commands stay snappy.
- **Single binary boundary** — only `foundry` is part of the supported public surface. The daemon is private and may change between releases.

For deeper dives, see [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) and [`docs/DAEMON-PROTOCOL.md`](docs/DAEMON-PROTOCOL.md).

---

## Build from source

Run these commands from `cli/`. You'll need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) specified in [`global.json`](global.json) and Python 3.8+.

```bash
# Restore + build everything (binaries land under artifacts/bin/).
dotnet build

# Run the test suite.
dotnet test foundry-local-cli.sln

# Iterate on a command without packaging.
dotnet run --project src/Foundry.Cli -- model list

# Publish a runnable distribution for your platform.
python build.py --rid <rid>
```

Supported `<rid>`s: `win-x64`, `win-arm64`, `osx-arm64`, `linux-x64`, `linux-arm64`.

`build.py` publishes both `foundry` and the private `foundrylocald` daemon into `artifacts/dist/<rid>/`. All build, intermediate, and publish outputs are centralized under `artifacts/`:

```
artifacts/
├─ bin/      # build outputs (per project + configuration + RID)
├─ obj/      # intermediates
├─ publish/  # AOT publish trees, ready to package
└─ dist/     # merged, runnable distributions
```

To wipe everything: `Remove-Item artifacts -Recurse -Force` (PowerShell) or `rm -rf artifacts` (bash).

---

## Project layout

```
src/
├─ Foundry.Cli/          # Public CLI, command tree, output renderers, prompts
├─ Foundry.Core/         # Shared contracts, DTOs, config, IPC, platform abstractions
├─ Foundry.Daemon/       # Private daemon, SDK host, IPC server, lifecycle
└─ Foundry.DaemonClient/ # CLI-side daemon gateway and IPC-backed services
tests/
├─ Foundry.Cli.Tests/
├─ Foundry.Core.Tests/
├─ Foundry.Daemon.Tests/
├─ Foundry.DaemonClient.Tests/
└─ Foundry.Integration.Tests/
packaging/                # MSIX (Windows), .pkg (macOS), tar.gz (Linux) packagers
docs/                     # Reference docs (commands, JSON, architecture, IPC)
```

The CLI is built on:

- [System.CommandLine](https://github.com/dotnet/command-line-api) — command tree and parsing
- [Spectre.Console](https://spectreconsole.net/) — tables, progress bars, interactive pickers
- [Microsoft.AI.Foundry.Local](https://github.com/microsoft/Foundry-Local) SDK — catalog, download, inference, transcription
- Native AOT — fast startup, self-contained, no runtime dependency

---

## Documentation

| Document | Purpose |
|---|---|
| [`docs/CLI-REFERENCE.md`](docs/CLI-REFERENCE.md) | Full command and option reference. |
| [`docs/JSON-API-REFERENCE.md`](docs/JSON-API-REFERENCE.md) | JSON output schemas and examples for automation. |
| [`docs/INTEGRATION-GUIDE.md`](docs/INTEGRATION-GUIDE.md) | Guidance for IDEs, extensions, scripts, and agent frameworks. |
| [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) | Implementation architecture and design rationale. |
| [`docs/DAEMON-PROTOCOL.md`](docs/DAEMON-PROTOCOL.md) | Internal IPC protocol notes for contributors and debugging. |
| [`docs/CONTRIBUTING.md`](docs/CONTRIBUTING.md) | Day-to-day developer workflow and conventions. |

---

## Contributing

This source was imported from the standalone CLI at revision
`4fe1aaf2d13f2ae46c27ee481689a589132c9f37`. Develop the CLI here alongside the SDK.

Issues and pull requests are welcome. For non-trivial changes, please open an issue first so we can discuss the approach.

A typical inner loop looks like this:

```bash
dotnet test foundry-local-cli.sln                              # full suite
dotnet test foundry-local-cli.sln --filter "Category=Unit"     # fast, no deps
dotnet run  --project src/Foundry.Cli -- <args>                # iterate on a command
```

See [`docs/CONTRIBUTING.md`](docs/CONTRIBUTING.md) for the full developer guide, including AOT constraints, DI conventions, and how to add a new command.

This project follows the [Microsoft Open Source Code of Conduct](https://opensource.microsoft.com/codeofconduct/). See [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md) for details.

---

## License

This CLI source is released under the [MIT License](LICENSE). Microsoft's published CLI preview binaries remain subject to the [Microsoft Software License Terms](../LICENSE). Third-party dependencies and models retain their own terms.

## Trademarks

This project may contain trademarks or logos for projects, products, or services. Authorized use of Microsoft trademarks or logos is subject to and must follow [Microsoft's Trademark & Brand Guidelines](https://www.microsoft.com/legal/intellectualproperty/trademarks/usage/general). Use of Microsoft trademarks or logos in modified versions of this project must not cause confusion or imply Microsoft sponsorship. Any use of third-party trademarks or logos is subject to those third parties' policies.
