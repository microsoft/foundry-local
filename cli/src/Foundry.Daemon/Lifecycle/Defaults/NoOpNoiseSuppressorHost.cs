// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// No-op <see cref="Foundry.Daemon.Lifecycle.Contracts.INoiseSuppressorHost"/>
/// used by the production lifecycle composition.
/// </summary>
/// <remarks>
/// The daemon process runs detached from the user's terminal — the host
/// process redirects its stdout / stderr into the rolling log file under
/// <c>~/.foundry/logs/</c>, so there is no interactive TTY to scrub during
/// SDK init. Native chatter from ONNX Runtime / CUDA EPs ends up in the log
/// file, where it belongs. The CLI side (which DOES own a TTY) keeps using
/// <c>WindowsNoiseSuppressor</c>; the daemon intentionally does not.
/// Tests and minimal compositions also use this no-op so they don't have to
/// wire a platform-specific suppressor.
/// </remarks>

using Foundry.Daemon.Lifecycle.Contracts;

namespace Foundry.Daemon.Lifecycle.Defaults;

internal sealed class NoOpNoiseSuppressorHost : INoiseSuppressorHost
{
    public IDisposable Activate() => NoOpDisposable.Instance;

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { /* no-op */ }
    }
}
