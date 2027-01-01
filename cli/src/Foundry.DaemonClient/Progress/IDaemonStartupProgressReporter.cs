// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc.Contracts;

namespace Foundry.DaemonClient.Progress;

/// <summary>
/// CLI-side hook surface for daemon startup UX. Implementations decide how
/// (or whether) to render the spawn banner and EP-progress widget. The
/// contract is deliberately small so JSON mode can plug in the no-op
/// <see cref="NullDaemonStartupProgressReporter"/> without conditionals at
/// every call site.
/// </summary>
public interface IDaemonStartupProgressReporter
{
    /// <summary>
    /// Drives the EP-download progress widget for the duration of
    /// <paramref name="waitForReady"/>. Implementations forward incoming
    /// <see cref="DaemonStartupEvent"/> heartbeats / EP progress to the UI
    /// and then await <paramref name="waitForReady"/>.
    /// </summary>
    Task TrackAsync(
        Func<IProgress<DaemonStartupEvent>, Task> waitForReady,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Called by IPC services right after the gateway has decided to spawn a
    /// fresh daemon process (i.e., a no-spawn try-connect just returned
    /// <see langword="null"/>). Implementations render the "Starting Foundry
    /// Local server" banner so the user understands why the next command is
    /// pausing. Idempotent: repeated calls within one CLI invocation render
    /// at most one banner.
    /// </summary>
    void OnSpawnStarted() { /* default: no-op for back-compat */ }

    /// <summary>
    /// Called by IPC services after a fresh spawn has finished its startup
    /// sequence and reached Ready. Implementations render the closing
    /// "Server ready" line; <paramref name="webUrls"/> is included in the
    /// rendered text when provided so users see the SDK's OpenAI-compatible
    /// endpoint URL once per spawn (relevant after an OS-assigned ephemeral
    /// port). Pass <see langword="null"/> if the calling service does not
    /// have URLs handy and doesn't want to pay for an extra round-trip.
    /// Must only be called after a matching <see cref="OnSpawnStarted"/>;
    /// no-op otherwise.
    /// </summary>
    void OnSpawnReady(IReadOnlyList<string>? webUrls) { /* default: no-op for back-compat */ }
}
