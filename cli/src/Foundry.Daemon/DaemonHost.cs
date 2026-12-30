// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using Foundry.Core.Services;
using Foundry.Daemon.Lifecycle;

namespace Foundry.Daemon;

/// <summary>
/// Host entry point for <c>foundrylocald</c>.
///
/// <para>
/// Parses <c>--log-level</c>, writes the startup banner, then runs the
/// daemon lifecycle (<see cref="DefaultDaemonLifecycle"/>): startup
/// orchestration → hold Ready until the cancellation token fires →
/// ordered shutdown. Tests inject a no-op
/// <see cref="DaemonLifecycleRunner"/> via the internal overload to keep
/// banner-only assertions fast and deterministic.
/// </para>
///
/// <para>
/// The class accepts an explicit <see cref="TextWriter"/> seam so unit tests
/// don't depend on the process-global <see cref="Console.Out"/>; the
/// production <see cref="Program"/> entry point passes <c>Console.Out</c>.
/// </para>
/// </summary>
public static class DaemonHost
{
    /// <summary>
    /// Lifecycle delegate signature. Receives the parsed runtime options and
    /// the stdout writer, must honour <paramref name="cancellationToken"/> for
    /// SIGINT / Ctrl+C, and returns the daemon's exit code.
    /// </summary>
    internal delegate Task<int> DaemonLifecycleRunner(
        DaemonRuntimeOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken);

    /// <summary>
    /// Global <c>--log-level</c> option. Exposed internally so tests
    /// can parse argument arrays and assert the bound value.
    /// </summary>
    internal static readonly Option<LogLevel> LogLevelOption = new("--log-level")
    {
        Description = "Logging verbosity (debug|info|warn|error). Defaults to info.",
        DefaultValueFactory = _ => LogLevel.Info,
        HelpName = "level",
    };

    /// <summary>
    /// Optional <c>--port</c>/<c>-p</c> override for the SDK web service.
    /// <c>null</c> means "use the daemon default" —
    /// <see cref="FoundryManagerFactory.DefaultPort"/>, an OS-assigned
    /// ephemeral port. The bound URL is reported via <c>daemon.web-urls</c> /
    /// <c>daemon.json</c> once the SDK web service is listening.
    /// </summary>
    internal static readonly Option<int?> PortOption = new("--port", "-p")
    {
        Description = "TCP port to bind the SDK's OpenAI-compatible web service to. Defaults to an OS-assigned ephemeral port; check 'foundry server status' for the bound URL.",
        HelpName = "port",
    };

    /// <summary>
    /// Optional <c>--idle-timeout</c> (in minutes). When set, the daemon
    /// auto-shuts down after the configured quiet period.
    /// </summary>
    internal static readonly Option<int?> IdleTimeoutOption = new("--idle-timeout")
    {
        Description = "Auto-shutdown after this many minutes of IPC + model inactivity.",
        HelpName = "minutes",
    };

    /// <summary>
    /// Optional model cache directory override. Passed through to the SDK before
    /// <c>FoundryLocalManager.CreateAsync</c> because the setting is fixed for
    /// the daemon process lifetime.
    /// </summary>
    internal static readonly Option<string?> CacheDirectoryOption = new("--cache-directory")
    {
        Description = "Model cache directory. Defaults to the SDK's app-data cache path.",
        HelpName = "path",
    };

    /// <summary>
    /// Production entry point — defers to <see cref="Console.Out"/> for the
    /// startup banner and to <see cref="DefaultDaemonLifecycle.RunAsync"/>
    /// for the real lifecycle. <see cref="Program.Main"/> is the only intended caller.
    /// </summary>
    public static Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
        => RunAsync(args, Console.Out, DefaultDaemonLifecycle.RunAsync, cancellationToken);

    /// <summary>
    /// Test-friendly entry point. Banner-only behaviour: the lifecycle is a
    /// no-op so existing arg-parsing tests don't have to wait on (or mock)
    /// the daemon lifecycle.
    /// </summary>
    internal static Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        CancellationToken cancellationToken = default)
        => RunAsync(args, stdout, NoOpLifecycle, cancellationToken);

    /// <summary>
    /// Test-friendly entry point that allows callers to inject a custom
    /// lifecycle runner. The lifecycle delegate is invoked with the parsed
    /// log level after the banner has been written; its return value is
    /// the host's exit code.
    /// </summary>
    internal static Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        DaemonLifecycleRunner lifecycle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(lifecycle);

        var logLevelSpecified = args.Any(IsLogLevelToken);
        var rootCommand = BuildRootCommand(stdout, lifecycle, logLevelSpecified);
        var configuration = new CommandLineConfiguration(rootCommand)
        {
            // We own banner output and (later) error rendering. Mirrors the
            // pattern in Foundry.Cli/Program.cs so the parser doesn't print
            // its own diagnostic before our handler runs.
            EnableDefaultExceptionHandler = false,
            // Program owns signal handling; let the lifecycle finish shutdown.
            ProcessTerminationTimeout = null,
            // Route parser-error and help/version output to the same writer
            // the test fixture captures, instead of process-global Console.*.
            Output = stdout,
            Error = stdout,
        };

        var parseResult = rootCommand.Parse(args, configuration);
        return parseResult.InvokeAsync(cancellationToken);
    }

    /// <summary>
    /// Builds the daemon's root command. Test-friendly because the banner-writing
    /// closure captures <paramref name="stdout"/> and <paramref name="lifecycle"/>
    /// directly — no static state.
    /// </summary>
    internal static RootCommand BuildRootCommand(TextWriter stdout, DaemonLifecycleRunner lifecycle, bool logLevelSpecified = false)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(lifecycle);

        var rootCommand = new RootCommand(
            "Foundry Local daemon (foundrylocald). Per-user background process " +
            "that owns the Foundry Local SDK and serves the Foundry CLI over IPC. " +
            "Not intended to be invoked directly by end users - the CLI spawns it on demand.");

        rootCommand.Add(LogLevelOption);
        rootCommand.Add(PortOption);
        rootCommand.Add(IdleTimeoutOption);
        rootCommand.Add(CacheDirectoryOption);

        rootCommand.SetAction(async (parseResult, cancellationToken) =>
        {
            var level = parseResult.GetValue(LogLevelOption);
            var port = parseResult.GetValue(PortOption);
            if (port is < 0 or > 65535)
            {
                stdout.WriteLine(
                    $"error: --port must be in the range 0..65535 (got {port}). " +
                    "Use 0 or omit --port for an OS-assigned ephemeral port.");
                return 2;
            }

            var idleMinutes = parseResult.GetValue(IdleTimeoutOption);
            var cacheDirectory = parseResult.GetValue(CacheDirectoryOption);
            var idleTimeout = idleMinutes is > 0
                ? (TimeSpan?)TimeSpan.FromMinutes(idleMinutes.Value)
                : null;
            var options = new DaemonRuntimeOptions(level, logLevelSpecified, port, idleTimeout, cacheDirectory);

            stdout.WriteLine(FormatBanner(GetVersion(), level));
            return await lifecycle(options, stdout, cancellationToken).ConfigureAwait(false);
        });

        return rootCommand;
    }

    /// <summary>No-op lifecycle used by the banner-only test seam.</summary>
    internal static Task<int> NoOpLifecycle(DaemonRuntimeOptions options, TextWriter stdout, CancellationToken cancellationToken)
        => Task.FromResult(0);

    private static bool IsLogLevelToken(string token) =>
        string.Equals(token, "--log-level", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("--log-level=", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Renders the one-line startup banner. Format is locked by
    /// <c>DaemonHostTests.RunAsync_BannerIncludesSemverVersion</c>.
    /// </summary>
    internal static string FormatBanner(string version, LogLevel level)
        => $"foundrylocald {version} starting (log-level={LogLevelToToken(level)})";

    /// <summary>
    /// Maps the enum to its lower-case CLI token. Kept explicit (no
    /// <c>ToString().ToLower()</c>) so the wire format never accidentally
    /// drifts with future enum renames or culture-sensitive lower-casing.
    /// </summary>
    internal static string LogLevelToToken(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug",
        LogLevel.Info => "info",
        LogLevel.Warn => "warn",
        LogLevel.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Unknown log level."),
    };

    /// <summary>
    /// Reads the daemon's assembly version using the AOT-compatible reflection
    /// path shared with the CLI (<see cref="VersionService"/> in Foundry.Core).
    /// Sourced from the <c>&lt;Version&gt;</c> MSBuild property in
    /// <c>Directory.Build.props</c>.
    /// </summary>
    private static string GetVersion()
        => new VersionService(typeof(DaemonHost).Assembly).GetVersion();
}
