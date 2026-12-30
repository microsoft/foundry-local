// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Errors;
using SysProcess = System.Diagnostics.Process;

namespace Foundry.DaemonClient.Process;

/// <summary>
/// Production <see cref="IProcessLauncher"/>. Spawns the <c>foundrylocald</c>
/// daemon using <see cref="System.Diagnostics.Process"/> without retaining the
/// CLI's standard streams.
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
/// Non-Windows: a fixed shell wrapper redirects the standard streams, then
/// replaces itself with the daemon, which detaches from the CLI's session.
/// The returned PID is the daemon PID.
/// </para>
/// <para>
/// A missing executable is reported as an installation problem. Other OS
/// launch failures include the selected working directory and native error.
/// </para>
/// </remarks>
internal sealed class SystemProcessLauncher : IProcessLauncher
{
    private readonly Func<System.Diagnostics.ProcessStartInfo, SysProcess?> _start;
    private readonly IEnvironmentReader _environment;

    public SystemProcessLauncher()
        : this(SysProcess.Start)
    {
    }

    internal SystemProcessLauncher(
        Func<System.Diagnostics.ProcessStartInfo, SysProcess?> start,
        IEnvironmentReader? environment = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        _start = start;
        _environment = environment ?? ProcessEnvironmentReader.Instance;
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

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = ResolveWorkingDirectory(executablePath, profile),
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
        };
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
            psi.Environment[DaemonPaths.DetachSessionEnvironmentVariable] = "1";
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("exec \"$@\" </dev/null >/dev/null 2>&1");
            psi.ArgumentList.Add("foundrylocald");
            psi.ArgumentList.Add(executablePath);
        }

        DaemonLaunchEnvironment.AddPathOverrides(psi.ArgumentList, _environment, profile);
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        SysProcess? child = null;
        try
        {
            child = _start(psi)
                ?? throw new DaemonUnreachableException(
                    $"OS refused to start foundrylocald at '{executablePath}' in working directory '{psi.WorkingDirectory}'.");
            return child.Id;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new DaemonUnreachableException(
                $"Failed to start foundrylocald at '{executablePath}' in working directory '{psi.WorkingDirectory}': {ex.Message}",
                hint: "Check that the working directory is accessible and that foundrylocald can be executed.",
                innerException: ex);
        }
        finally
        {
            child?.Dispose();
        }
    }

    private static string ResolveWorkingDirectory(string executablePath, string profile)
    {
        // Prefer the profile to the install directory so the daemon does not pin an
        // invocation directory or prevent the CLI installation from being replaced.
        return Path.IsPathFullyQualified(profile) && Directory.Exists(profile)
            ? profile
            : Path.GetDirectoryName(executablePath)!;
    }
}
