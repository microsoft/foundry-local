// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;

namespace Foundry.DaemonClient.Process;

internal interface IDaemonProcessMonitor
{
    Task<DaemonDiscoveryInfo?> CaptureAsync(CancellationToken cancellationToken);

    bool IsPresent(DaemonDiscoveryInfo daemon);
}

internal sealed class SystemDaemonProcessMonitor : IDaemonProcessMonitor
{
    private readonly Func<System.Diagnostics.Process[]> _getProcesses;
    private readonly string _daemonProcessName;

    public SystemDaemonProcessMonitor()
        : this(System.Diagnostics.Process.GetProcesses, "foundrylocald")
    {
    }

    internal SystemDaemonProcessMonitor(
        Func<System.Diagnostics.Process[]> getProcesses,
        string daemonProcessName)
    {
        ArgumentNullException.ThrowIfNull(getProcesses);
        ArgumentException.ThrowIfNullOrWhiteSpace(daemonProcessName);
        _getProcesses = getProcesses;
        _daemonProcessName = daemonProcessName;
    }

    public Task<DaemonDiscoveryInfo?> CaptureAsync(CancellationToken cancellationToken) =>
        DaemonDiscoveryFile.TryReadAsync(cancellationToken);

    public bool IsPresent(DaemonDiscoveryInfo daemon)
    {
        ArgumentNullException.ThrowIfNull(daemon);

        var processes = _getProcesses();
        try
        {
            foreach (var process in processes)
            {
                if (process.Id != daemon.ProcessId)
                {
                    continue;
                }

                try
                {
                    if (!string.Equals(process.ProcessName, _daemonProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    // StartedAt is recorded after daemon startup completes. A
                    // process with the same PID that started later is a reused
                    // PID, not the daemon captured from daemon.json.
                    return process.StartTime.ToUniversalTime() <= daemon.StartedAt.UtcDateTime;
                }
                catch (InvalidOperationException)
                {
                    // A termination-pending process can report HasExited while
                    // remaining enumerable. Treat it as present until the OS
                    // removes the PID so server stop cannot report false success.
                    return true;
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }
}
