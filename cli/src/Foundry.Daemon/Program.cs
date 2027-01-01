// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundry.Core.Daemon;

namespace Foundry.Daemon;

/// <summary>
/// Daemon process entry point. Forwards to <see cref="DaemonHost.RunAsync(string[], CancellationToken)"/>.
///
/// <para>
/// Wires SIGINT / Ctrl+C into a <see cref="CancellationTokenSource"/>
/// so the lifecycle's Ready-state delay unblocks and
/// <c>DaemonShutdown.RunAsync</c> runs to completion before the process exits.
/// SIGTERM on Linux/macOS follows the same awaited shutdown path.
/// </para>
/// </summary>
public static partial class Program
{
    [LibraryImport("libc", EntryPoint = "setsid", SetLastError = true)]
    private static partial int CreateSession();

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "setsid", SetLastError = true)]
    private static partial int CreateMacSession();

    public static async Task<int> Main(string[] args)
    {
        args = DaemonLaunchEnvironment.ApplyPathOverrides(args, Environment.SetEnvironmentVariable);

        if (!OperatingSystem.IsWindows() &&
            Environment.GetEnvironmentVariable(DaemonPaths.DetachSessionEnvironmentVariable) == "1")
        {
            Environment.SetEnvironmentVariable(DaemonPaths.DetachSessionEnvironmentVariable, null);
            if ((OperatingSystem.IsMacOS() ? CreateMacSession() : CreateSession()) < 0)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), "Could not detach the daemon session.");
            }
        }

        using var cts = new CancellationTokenSource();

        ConsoleCancelEventHandler onCancel = (_, eventArgs) =>
        {
            // Tell the .NET runtime not to terminate the process — we'll
            // run the shutdown sequence and exit cleanly with the lifecycle's
            // exit code.
            eventArgs.Cancel = true;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        };

        using var terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        });

        Console.CancelKeyPress += onCancel;
        try
        {
            return await DaemonHost.RunAsync(args, cts.Token).ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }
}
