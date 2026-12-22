// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using SysProcess = System.Diagnostics.Process;

namespace Foundry.DaemonClient.Process;

/// <summary>
/// Production <see cref="IProcessLauncher"/>. Spawns the <c>foundrylocald</c>
/// daemon using <see cref="System.Diagnostics.Process"/>. On Windows it is
/// launched so it does not inherit — and so cannot hold open — the CLI's
/// stdout/stderr.
/// </summary>
/// <remarks>
/// <para>
/// Windows: launched with <c>UseShellExecute=true</c> + <c>WindowStyle=Hidden</c>.
/// ShellExecute does not pass the parent's handles to the child, so a piped or
/// captured CLI invocation (e.g. <c>out=$(foundry server start)</c>) is not left
/// blocking on EOF for a pipe the long-lived daemon would otherwise keep open.
/// (<c>UseShellExecute=false</c> — with or without redirected stdio — inherits or
/// leaks the CLI's stdout handle to the daemon on Windows.)
/// </para>
/// <para>
/// Non-Windows: launched with <c>UseShellExecute=false</c>. ShellExecute targets
/// document/URL handlers rather than background processes, and <c>CreateNoWindow</c>
/// has no effect outside Windows. This launcher does not move the daemon into a new
/// session on Unix.
/// </para>
/// <para>
/// When the executable does not exist (corrupt install), the
/// <see cref="System.ComponentModel.Win32Exception"/> from
/// <c>Process.Start</c> is wrapped in a
/// <see cref="DaemonUnreachableException"/> with a clear hint so the
/// user knows to reinstall rather than chasing a stack trace.
/// </para>
/// </remarks>
internal sealed class SystemProcessLauncher : IProcessLauncher
{
    private readonly Func<System.Diagnostics.ProcessStartInfo, SysProcess?> _start;

    public SystemProcessLauncher()
        : this(SysProcess.Start)
    {
    }

    internal SystemProcessLauncher(Func<System.Diagnostics.ProcessStartInfo, SysProcess?> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        _start = start;
    }

    public int Launch(string executablePath, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        ct.ThrowIfCancellationRequested();

        if (!File.Exists(executablePath))
        {
            throw new DaemonUnreachableException(
                $"foundrylocald not found at '{executablePath}'. The Foundry CLI install appears to be corrupt — please reinstall.");
        }

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = executablePath,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
        };
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        if (OperatingSystem.IsWindows())
        {
            // Launch through ShellExecute so the daemon does not inherit the
            // CLI's stdio handles. With UseShellExecute=false the child inherits
            // (or, when redirecting, leaks via bInheritHandles) our stdout/stderr,
            // so a piped or captured CLI invocation (e.g.
            // `out=$(foundry server start)`) blocks on EOF until the daemon exits.
            // ShellExecute passes no handles; WindowStyle=Hidden keeps it invisible.
            psi.UseShellExecute = true;
        }
        else
        {
            // Non-Windows: ShellExecute isn't the right mechanism for a background
            // daemon, so launch directly. CreateNoWindow only affects Windows, so
            // it is harmless here.
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
        }

        SysProcess? child = null;
        try
        {
            child = _start(psi)
                ?? throw new DaemonUnreachableException(
                    $"OS refused to start foundrylocald at '{executablePath}'.");
            return child.Id;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new DaemonUnreachableException(
                $"Failed to start foundrylocald at '{executablePath}': {ex.Message}. Please reinstall the Foundry CLI.",
                innerException: ex);
        }
        finally
        {
            // Release the handle so we don't accidentally keep the process
            // group bound to the CLI. The daemon owns its own lifecycle from
            // here on (idle timeout, `server stop`).
            child?.Dispose();
        }
    }
}
