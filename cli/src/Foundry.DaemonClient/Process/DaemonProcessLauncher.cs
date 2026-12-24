// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.DaemonClient.Process;

/// <summary>
/// Resolves the path to the <c>foundrylocald</c> binary that ships alongside
/// the CLI and delegates the actual spawn to <see cref="IProcessLauncher"/>.
/// </summary>
/// <remarks>
/// Resolution rule:
/// <c>Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, OperatingSystem.IsWindows() ? "foundrylocald.exe" : "foundrylocald")</c>.
/// We never look on PATH — the daemon is a private implementation file shipped
/// inside the CLI install directory.
/// </remarks>
internal sealed class DaemonProcessLauncher
{
    /// <summary>Default executable name on the current OS.</summary>
    public static string ExecutableName => OperatingSystem.IsWindows() ? "foundrylocald.exe" : "foundrylocald";

    private readonly IProcessLauncher _launcher;
    private readonly Func<string?> _processPathProvider;

    public DaemonProcessLauncher(IProcessLauncher launcher)
        : this(launcher, () => Environment.ProcessPath)
    {
    }

    /// <summary>
    /// Test-friendly overload: lets unit tests inject a fake
    /// <c>Environment.ProcessPath</c> so the resolution rule can be exercised
    /// without writing real binaries to disk.
    /// </summary>
    public DaemonProcessLauncher(IProcessLauncher launcher, Func<string?> processPathProvider)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(processPathProvider);
        _launcher = launcher;
        _processPathProvider = processPathProvider;
    }

    /// <summary>
    /// Resolves the daemon path and spawns it detached. Returns the OS
    /// process id of the spawned daemon. Caller is responsible for waiting
    /// on IPC liveness — the launcher does not poll.
    /// </summary>
    public int Spawn(IReadOnlyList<string>? arguments = null, CancellationToken ct = default)
    {
        var executablePath = ResolveDaemonPath();
        return _launcher.Launch(executablePath, arguments ?? Array.Empty<string>(), ct);
    }

    /// <summary>
    /// Returns the absolute path to the <c>foundrylocald</c> binary that
    /// should ship alongside the CLI. Public so the gateway can include it
    /// in error messages without re-implementing the rule.
    /// </summary>
    public string ResolveDaemonPath()
    {
        var processPath = _processPathProvider()
            ?? throw new Foundry.Core.Errors.DaemonUnreachableException(
                "Environment.ProcessPath was null — cannot resolve foundrylocald location.");

        var dir = Path.GetDirectoryName(processPath)
            ?? throw new Foundry.Core.Errors.DaemonUnreachableException(
                $"Could not determine install directory from process path '{processPath}'.");

        return Path.Combine(dir, ExecutableName);
    }
}
