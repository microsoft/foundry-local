# Foundry Local JavaScript SDK design

The `foundry-local-sdk` npm package is a Node.js binding for the Foundry Local runtime.
The [public TypeScript exports](../src/index.ts) call the [Node-API addon](../native/src/addon.cc)
through the TypeScript detail layer. The addon uses the
[C++ wrapper](../../cpp/include/foundry_local/foundry_local_cpp.h), which calls the versioned
[C ABI](../../cpp/include/foundry_local/foundry_local_c.h).

## Inference and ownership

Applications construct a task-specific session with a loaded model. Requests and responses use typed
items, and streaming exposes an async iterable. Blocking operations run on a worker; native streaming
callbacks use a thread-safe function to reach the JavaScript event loop. Explicit synchronous APIs use
separate native entry points.

The addon holds the native handles for managers, models, sessions, requests, and queues. Use explicit
disposal for deterministic cleanup. Buffers passed to requests stay pinned until native code releases
them; callers must not modify those buffers during that period.

## Distribution

The npm package ships the Node-API addon and the Foundry Local native library. The
[`npm install` hook](../script/install-native.cjs) fetches and stages ONNX Runtime and GenAI.
See the [package README](../README.md) for build and packaging commands and the
[runtime loading contract](../../cpp/docs/OrtRuntimeLoading.md) for dependency discovery.

See the [implementation guide](../../../.github/instructions/js-sdk.instructions.md) and
[item conventions](../../../.github/instructions/js-sdk-items.instructions.md) before changing the binding.
