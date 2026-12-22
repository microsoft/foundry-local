// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon;

/// <summary>
/// Daemon process entry point. Forwards to <see cref="DaemonHost.RunAsync(string[], CancellationToken)"/>.
///
/// <para>
/// Wires SIGINT / Ctrl+C into a <see cref="CancellationTokenSource"/>
/// so the lifecycle's Ready-state delay unblocks and
/// <c>DaemonShutdown.RunAsync</c> runs to completion before the process exits.
/// SIGTERM (Linux/macOS daemon manager kill) is mapped to the same path via
/// <see cref="AppDomain.ProcessExit"/>.
/// </para>
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();

        Console.CancelKeyPress += (_, eventArgs) =>
        {
            // Tell the .NET runtime not to terminate the process — we'll
            // run the shutdown sequence and exit cleanly with the lifecycle's
            // exit code.
            eventArgs.Cancel = true;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };

        return await DaemonHost.RunAsync(args, cts.Token).ConfigureAwait(false);
    }
}
