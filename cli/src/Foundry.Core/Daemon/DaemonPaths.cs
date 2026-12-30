// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;

namespace Foundry.Core.Daemon;

/// <summary>
/// Resolves filesystem locations the daemon and CLI share — the
/// per-user state directory (<c>daemon.json</c>, <c>daemon.lock</c>) and the
/// log directory under the configuration home.
/// </summary>
/// <remarks>
/// <para>
/// Default home is <c>~/.foundry</c> (resolved via
/// <see cref="Environment.SpecialFolder.UserProfile"/> for cross-platform
/// portability). The <c>FOUNDRY_HOME</c> environment variable overrides
/// this — used by integration tests to keep per-test state isolated, and by
/// users who want to relocate state (e.g., onto a different disk).
/// </para>
/// <para>
/// All methods are pure: they only compute paths. They do NOT create
/// directories or files — the consumer is responsible for that
/// (<see cref="DaemonDiscoveryFile"/> and <see cref="DaemonLockFile"/> both
/// ensure-create the home directory before writing).
/// </para>
/// </remarks>
public static class DaemonPaths
{
    /// <summary>Internal launch marker for a Unix daemon started by the CLI.</summary>
    public const string DetachSessionEnvironmentVariable = "FOUNDRY_DAEMON_DETACH_SESSION";

    /// <summary>Environment variable that overrides the default home directory.</summary>
    public const string HomeEnvironmentVariable = "FOUNDRY_HOME";

    /// <summary>Filename of the daemon's discovery / metadata file.</summary>
    public const string DiscoveryFileName = "daemon.json";

    /// <summary>Filename of the CLI-side spawn lock.</summary>
    public const string LockFileName = "daemon.lock";

    /// <summary>Subdirectory inside the home directory used for daily-rotated logs.</summary>
    public const string LogsDirectoryName = "logs";

    /// <summary>
    /// Filename prefix used by the daemon's daily log files
    /// (<c>foundrylocald-YYYY-MM-DD.log</c>). Shared by the daemon-side
    /// <c>DaemonFileLoggerProvider</c> (the writer) and the CLI's
    /// <c>server logs</c> command (the reader) so the two cannot drift.
    /// </summary>
    public const string DaemonLogFilePrefix = "foundrylocald-";

    /// <summary>Filename extension used by the daemon's daily log files.</summary>
    public const string DaemonLogFileExtension = ".log";

    /// <summary>
    /// Resolves the per-user Foundry home directory.
    /// </summary>
    /// <remarks>
    /// Resolution order:
    /// <list type="number">
    ///   <item><c>FOUNDRY_HOME</c> environment variable, if set and non-empty.</item>
    ///   <item><c>$([Environment]::GetFolderPath(UserProfile))/.foundry</c> otherwise.</item>
    /// </list>
    /// The returned path is NOT guaranteed to exist on disk.
    /// </remarks>
    public static string GetHome()
    {
        var fromEnv = Environment.GetEnvironmentVariable(HomeEnvironmentVariable);
        if (!string.IsNullOrEmpty(fromEnv))
        {
            return fromEnv;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, ".foundry");
    }

    /// <summary>Path to the discovery file (<c>~/.foundry/daemon.json</c>).</summary>
    public static string GetDiscoveryFilePath() => Path.Combine(GetHome(), DiscoveryFileName);

    /// <summary>Path to the spawn lock file (<c>~/.foundry/daemon.lock</c>).</summary>
    public static string GetLockFilePath() => Path.Combine(GetHome(), LockFileName);

    /// <summary>Path to the logs directory under <c>FOUNDRYLOCAL_HOME</c> or <c>~/.foundry</c>.</summary>
    public static string GetLogsDirectory()
        => Path.Combine(new DefaultConfigPathProvider(ProcessEnvironmentReader.Instance).ConfigDirectory, LogsDirectoryName);

    /// <summary>Legacy log discovery directory under the daemon state home.</summary>
    public static string GetLegacyLogsDirectory() => Path.Combine(GetHome(), LogsDirectoryName);

    /// <summary>
    /// Ensures <see cref="GetHome"/> exists on disk, creating it (and any
    /// missing parents) if needed. Returns the same path
    /// <see cref="GetHome"/> reports.
    /// </summary>
    public static string EnsureHome()
    {
        var home = GetHome();
        Directory.CreateDirectory(home);
        return home;
    }
}
