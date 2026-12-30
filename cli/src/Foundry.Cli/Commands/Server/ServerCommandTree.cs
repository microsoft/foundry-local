// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Foundry.Cli.Commands.Server;

/// <summary>
/// Builds the <c>foundry server</c> subcommand tree — start, stop, restart,
/// status, and logs. All subcommands are thin wrappers around the daemon control
/// plane: <see cref="IServerService"/> for start/stop/status and a direct
/// daily-log read for logs.
/// </summary>
internal static class ServerCommandTree
{
    public static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var serverCommand = new Command("server", "Start, stop, restart, inspect, and troubleshoot the local Foundry daemon");

        // No-op default action when a user runs `foundry server` with no
        // subcommand — render a friendly hint through the renderer so the
        // message respects --output.
        serverCommand.SetAction(parseResult =>
        {
            var outputMode = parseResult.GetValue(Program.OutputOption);
            using var sp = serviceFactory(outputMode);
            sp.GetRequiredService<IOutputRenderer>().RenderInfo(
                "Use 'foundry server --help' to see server commands.");
            return 0;
        });

        serverCommand.Add(BuildStartCommand(serviceFactory));
        serverCommand.Add(BuildStopCommand(serviceFactory));
        serverCommand.Add(BuildRestartCommand(serviceFactory));
        serverCommand.Add(BuildStatusCommand(serviceFactory));
        serverCommand.Add(BuildLogsCommand(serviceFactory));
        return serverCommand;
    }

    // ---------------------------------------------------------------- start

    private static Command BuildStartCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("start", "Start the Foundry daemon and OpenAI-compatible local service");

        var (portOption, idleTimeoutOption) = AddStartOptions(command);

        command.SetAction((parseResult, ct) => RunStartAsync(
            parseResult, serviceFactory, portOption, idleTimeoutOption, ct));

        return command;
    }

    private static (Option<int?> Port, Option<int?> IdleTimeout) AddStartOptions(Command command)
    {
        var portOption = new Option<int?>("--port", "-p")
        {
            Description = "TCP port for the local service. Use 0 for an OS-assigned port; omit to use configuration.",
            HelpName = "port",
        };
        var idleTimeoutOption = new Option<int?>("--idle-timeout")
        {
            Description = "Stop after this many minutes without CLI requests. Direct HTTP requests do not count. Use 0 to disable or omit to use configuration.",
            HelpName = "minutes",
        };
        command.Add(portOption);
        command.Add(idleTimeoutOption);
        return (portOption, idleTimeoutOption);
    }

    internal static async Task<int> RunStartAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Option<int?> portOption,
        Option<int?> idleTimeoutOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var port = parseResult.GetValue(portOption);
        var idleTimeoutMinutes = parseResult.GetValue(idleTimeoutOption);

        ValidateStartArguments(port, idleTimeoutMinutes);

        await using var sp = serviceFactory(outputMode);
        var server = sp.GetRequiredService<IServerService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var config = sp.GetService<IConfigResolver>();

        var plan = BuildStartPlan(port, idleTimeoutMinutes, config);

        // Pre-check (no-spawn) so we can tailor the post-start banner
        // without leaking gateway internals into the command. Race-window
        // between this and StartAsync is acceptable for UX-only copy.
        var preStatus = await server.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var alreadyRunning = preStatus.Running;

        var status = await server.StartAsync(plan.SpawnOptions, cancellationToken).ConfigureAwait(false);

        if (outputMode == OutputMode.Json)
        {
            var responsePort = TryGetPort(status.Urls) ?? (alreadyRunning ? null : plan.EffectivePort);
            int? responseIdleTimeout = alreadyRunning || plan.EffectiveIdleTimeout is null
                ? null
                : (int)Math.Round(plan.EffectiveIdleTimeout.Value.TotalMinutes, MidpointRounding.AwayFromZero);
            renderer.RenderJson(
                new ServerStartResponse
                {
                    Running = status.Running,
                    WebUrls = status.Urls,
                    Port = responsePort,
                    IdleTimeoutMinutes = responseIdleTimeout,
                },
                ServerCommandsJsonContext.Default.ServerStartResponse);
            return 0;
        }

        if (alreadyRunning)
        {
            renderer.RenderInfo("Server is already running.");
            // Only emit the disclaimer when the user actually passed args we
            // had to ignore — silence in the common case.
            if (port is not null || idleTimeoutMinutes is not null)
            {
                renderer.RenderInfo(
                    "--port and --idle-timeout were ignored. The running daemon's existing configuration is in effect.");
            }
            // The startup-progress reporter doesn't run on the already-running
            // path, so `server start` is the one place that owns the URL block
            // for users who explicitly asked "what's the address?". For the
            // spawn path, the adapter's "Server ready (URL)" line is the
            // authoritative URL surface — duplicating here would just be
            // noise.
            if (status.Urls.Count > 0)
            {
                var ansi = sp.GetService<IAnsiConsole>() ?? Output.AnsiConsoleFactory.Create();
                foreach (var url in status.Urls)
                {
                    ansi.MarkupLineInterpolated($"  [grey]{url}[/]");
                }
                Output.WebServiceUrls.RenderApiUrls(ansi, status.Urls);
            }
        }

        return 0;
    }

    private static void ValidateStartArguments(int? port, int? idleTimeoutMinutes)
    {
        if (port is < 0 or > 65535)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"--port must be between 0 and 65535 (got {port}).",
                hint: "Use 0 for an OS-assigned port, or omit --port to use the configured value.");
        }
        if (idleTimeoutMinutes is < 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"--idle-timeout must be zero or greater (got {idleTimeoutMinutes}).",
                hint: "Use 0 to disable, or omit --idle-timeout to use the configured value.");
        }
    }

    private sealed record StartPlan(
        DaemonSpawnOptions? SpawnOptions,
        int? EffectivePort,
        TimeSpan? EffectiveIdleTimeout);

    private static StartPlan BuildStartPlan(
        int? port,
        int? idleTimeoutMinutes,
        IConfigResolver? config)
    {
        var effectivePort = port ?? config?.ResolveServerPortOverride();
        var effectiveLogLevel = config?.ResolveLogLevel();
        var idleExplicitlyProvided = idleTimeoutMinutes is { };
        var effectiveIdleTimeout = idleExplicitlyProvided
            ? (idleTimeoutMinutes!.Value > 0 ? TimeSpan.FromMinutes(idleTimeoutMinutes.Value) : (TimeSpan?)null)
            : config?.ResolveIdleTimeout();
        var cacheDirectory = config?.ResolveCacheDirectory();

        // When the user explicitly provided --idle-timeout (including 0 to
        // disable), force spawn options to be non-null so the explicit value
        // overrides config-derived spawn options, which would otherwise
        // re-apply the resolver's default and silently re-enable the timeout.
        var spawnOptions =
            effectivePort is null && effectiveIdleTimeout is null && !idleExplicitlyProvided && string.IsNullOrWhiteSpace(cacheDirectory)
                && string.IsNullOrWhiteSpace(effectiveLogLevel)
                ? null
                : new DaemonSpawnOptions(
                    Port: effectivePort,
                    IdleTimeout: effectiveIdleTimeout,
                    CacheDirectory: cacheDirectory,
                    LogLevel: effectiveLogLevel);

        return new StartPlan(spawnOptions, effectivePort, effectiveIdleTimeout);
    }

    private static int? TryGetPort(IReadOnlyList<string> urls)
    {
        foreach (var url in urls)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Port >= 0)
            {
                return parsed.Port;
            }
        }

        return null;
    }

    // ----------------------------------------------------------------- stop

    private static Command BuildStopCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("stop", "Stop the Foundry daemon");
        command.SetAction((parseResult, ct) => RunStopAsync(parseResult, serviceFactory, ct));
        return command;
    }

    internal static async Task<int> RunStopAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        await using var sp = serviceFactory(outputMode);
        var server = sp.GetRequiredService<IServerService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        await server.StopAsync(cancellationToken).ConfigureAwait(false);
        renderer.RenderSuccess("Server stopped.");
        return 0;
    }

    // -------------------------------------------------------------- restart

    private static Command BuildRestartCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("restart", "Restart the Foundry daemon and OpenAI-compatible local service");

        var (portOption, idleTimeoutOption) = AddStartOptions(command);

        command.SetAction((parseResult, ct) => RunRestartAsync(
            parseResult, serviceFactory, portOption, idleTimeoutOption, ct));

        return command;
    }

    internal static async Task<int> RunRestartAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Option<int?> portOption,
        Option<int?> idleTimeoutOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var port = parseResult.GetValue(portOption);
        var idleTimeoutMinutes = parseResult.GetValue(idleTimeoutOption);

        ValidateStartArguments(port, idleTimeoutMinutes);

        await using var sp = serviceFactory(outputMode);
        var server = sp.GetRequiredService<IServerService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var config = sp.GetService<IConfigResolver>();
        var plan = BuildStartPlan(port, idleTimeoutMinutes, config);

        var status = await server.RestartAsync(plan.SpawnOptions, cancellationToken).ConfigureAwait(false);

        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(
                new ServerStartResponse
                {
                    Running = status.Running,
                    WebUrls = status.Urls,
                    Port = TryGetPort(status.Urls) ?? plan.EffectivePort,
                    IdleTimeoutMinutes = plan.EffectiveIdleTimeout is null
                        ? null
                        : (int)Math.Round(plan.EffectiveIdleTimeout.Value.TotalMinutes, MidpointRounding.AwayFromZero),
                },
                ServerCommandsJsonContext.Default.ServerStartResponse);
            return 0;
        }

        renderer.RenderSuccess("Server restarted.");
        // Spawn-path URL output is owned by DaemonStartupProgressReporterAdapter
        // ("Server ready (URL)"). Don't duplicate it here — restart always goes
        // through the spawn path because WaitUntilStoppedAsync confirmed the
        // old daemon exited.
        return 0;
    }

    // --------------------------------------------------------------- status

    private static Command BuildStatusCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("status", "Show daemon state, URLs, PID, uptime, and log location");
        command.SetAction((parseResult, ct) => RunStatusAsync(parseResult, serviceFactory, ct));
        return command;
    }

    internal static async Task<int> RunStatusAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        CancellationToken cancellationToken)
        => await RunStatusAsync(parseResult, serviceFactory, TimeProvider.System, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Test seam: lets unit tests inject a deterministic clock so the
    /// uptime-formatting assertions don't drift between machines.
    /// </summary>
    internal static async Task<int> RunStatusAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        await using var sp = serviceFactory(outputMode);
        var server = sp.GetRequiredService<IServerService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        var live = await server.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var discovery = await DaemonDiscoveryFile.TryReadAsync(cancellationToken).ConfigureAwait(false);

        // "Not running" only when we have no IPC handshake AND no leftover
        // discovery file — same condition as before, but now driven by the
        // tri-state State property instead of the boolean Running shortcut.
        if (live.State is null && discovery is null)
        {
            if (outputMode == OutputMode.Json)
            {
                renderer.RenderJson(
                    new ServerStatusResponse { Running = false, State = "not_running" },
                    ServerCommandsJsonContext.Default.ServerStatusResponse);
            }
            else
            {
                renderer.RenderInfo("Server is not running.");
            }
            return 0;
        }

        var now = timeProvider.GetUtcNow();
        string? uptime = discovery is { } d
            ? UptimeFormatter.Format(now - d.StartedAt)
            : null;

        var stateToken = StateToken(live.State);

        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(
                new ServerStatusResponse
                {
                    Running = live.Running,
                    State = stateToken,
                    Diagnostic = live.Diagnostic,
                    Pid = discovery?.ProcessId,
                    WebUrls = discovery?.WebUrls ?? (live.Urls.Count > 0 ? live.Urls : null),
                    StartedAt = discovery?.StartedAt,
                    Uptime = uptime,
                    LogFile = discovery?.LogFile,
                },
                ServerCommandsJsonContext.Default.ServerStatusResponse);
            return 0;
        }

        // Text mode: simple key/value table via Spectre. We deliberately keep
        // this lean — wire-protocol/SDK/package versions are diagnostic info
        // useful for support bundles, not day-to-day status. The user-quotable
        // daemon version is left to a future `foundry doctor` command.
        var ansi = sp.GetService<IAnsiConsole>() ?? Output.AnsiConsoleFactory.Create();
        var rows = new List<(string key, string value)>(8)
        {
            ("State", StateLabel(stateToken)),
        };
        if (live.Diagnostic is { } diag && diag.Length > 0)
        {
            rows.Add(("Diagnostic", diag));
        }
        if (discovery is { } info)
        {
            rows.Add(("PID", info.ProcessId.ToString(CultureInfo.InvariantCulture)));
            rows.Add(("Started", info.StartedAt.ToString("u", CultureInfo.InvariantCulture)));
            if (uptime is not null) rows.Add(("Uptime", uptime));
            if (info.WebUrls.Count > 0) rows.Add(("Web URLs", string.Join(", ", info.WebUrls)));
            if (!string.IsNullOrEmpty(info.LogFile)) rows.Add(("Log file", info.LogFile));
        }
        else if (live.Urls.Count > 0)
        {
            rows.Add(("Web URLs", string.Join(", ", live.Urls)));
        }
        rows.AddRange(Output.WebServiceUrls.GetApiUrls(discovery?.WebUrls ?? live.Urls));

        var table = new Spectre.Console.Table().AddColumn(string.Empty).AddColumn(string.Empty);
        table.Border = TableBorder.None;
        table.ShowHeaders = false;
        foreach (var (k, v) in rows)
        {
            table.AddRow(new Markup($"[bold]{Markup.Escape(k)}[/]"), new Markup(Markup.Escape(v)));
        }
        ansi.Write(table);
        return 0;
    }

    /// <summary>
    /// Maps the IPC-side <see cref="DaemonState"/> (or <see langword="null"/>
    /// when no daemon is listening but a stale <c>daemon.json</c> exists) to
    /// the lower-case wire token rendered in both text and JSON output.
    /// </summary>
    internal static string StateToken(DaemonState? state) => state switch
    {
        DaemonState.Bootstrap => "bootstrap",
        DaemonState.Initializing => "initializing",
        DaemonState.Ready => "ready",
        DaemonState.Stopping => "stopping",
        DaemonState.Failed => "failed",
        _ => "not_running",
    };

    /// <summary>
    /// Human-readable label for a daemon state token. Used in text-mode output
    /// where the snake_case wire token (<see cref="StateToken"/>) would otherwise
    /// leak through to end users. JSON output continues to use the stable
    /// snake_case token via <see cref="StateToken"/>.
    /// </summary>
    internal static string StateLabel(string token) => token switch
    {
        "bootstrap" => "Starting up",
        "initializing" => "Initializing",
        "ready" => "Ready",
        "stopping" => "Stopping",
        "failed" => "Failed",
        "not_running" => "Not running",
        _ => token,
    };

    // ----------------------------------------------------------------- logs

    private static Command BuildLogsCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("logs", "Show or follow daemon and SDK log lines");

        var linesOption = new Option<int>("--lines", "-n")
        {
            Description = "Number of recent log lines to show (default 50, must be > 0).",
            DefaultValueFactory = _ => 50,
            HelpName = "n",
        };
        var followOption = new Option<bool>("--follow", "-f")
        {
            Description = "Stream new log lines as they are appended.",
        };
        command.Add(linesOption);
        command.Add(followOption);

        command.SetAction((parseResult, ct) => RunLogsAsync(
            parseResult, serviceFactory, linesOption, followOption, tailer: null, ct));

        return command;
    }

    /// <summary>
    /// Logs entry point. <paramref name="tailer"/> is injectable so unit
    /// tests don't have to wait on real disk I/O for the follow path.
    /// </summary>
    internal static async Task<int> RunLogsAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Option<int> linesOption,
        Option<bool> followOption,
        ILogTailer? tailer,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var lines = parseResult.GetValue(linesOption);
        var follow = parseResult.GetValue(followOption);

        // Logs are raw multi-line text (potentially from multiple sources)
        // and don't fit a single JSON envelope. Mirror the chat command's
        // pattern so scripts get a deterministic exit instead of garbled
        // output.
        if (outputMode == OutputMode.Json)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "'foundry server logs' streams raw text and does not support --output json.",
                hint: $"Re-run without --output json, or read the log files under '{DaemonPaths.GetLogsDirectory()}'.");
        }

        if (lines <= 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"--lines must be greater than zero (got {lines}).");
        }

        await using var sp = serviceFactory(outputMode);
        var ansi = sp.GetService<IAnsiConsole>() ?? Output.AnsiConsoleFactory.Create();

        var sources = await ResolveLogSourcesAsync(cancellationToken).ConfigureAwait(false);
        if (sources.Count == 0)
        {
            throw new FoundryException(
                ErrorCode.FileIoError,
                "No daemon logs found.",
                hint: "Run 'foundry server start' to start the daemon and create logs.");
        }

        var effectiveTailer = tailer ?? sp.GetService<ILogTailer>() ?? new FileLogTailer();
        var offsets = new long[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (i > 0) ansi.WriteLine();
            ansi.MarkupLineInterpolated($"[grey]── {source.Label} ── {Path.GetFileName(source.Path)} ──[/]");
            var snapshot = await effectiveTailer.ReadLastLinesAsync(source.Path, lines, cancellationToken).ConfigureAwait(false);
            offsets[i] = snapshot.EndOffset;
            foreach (var line in snapshot.Lines)
            {
                ansi.WriteLine(line);
            }
        }

        if (!follow)
        {
            return 0;
        }

        // Follow mode: fan out one pump per source so the user sees live
        // updates from every category. A short section header is emitted
        // whenever the active source switches, so interleaved output stays
        // readable without timestamping every line.
        var writeSync = new object();
        string? lastEmittedLabel = null;
        var pumps = new Task[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var src = sources[i];
            var offset = offsets[i];
            pumps[i] = Task.Run(async () =>
            {
                try
                {
                    await foreach (var chunk in effectiveTailer.FollowAsync(src.Path, offset, src.FindSuccessor, cancellationToken)
                        .ConfigureAwait(false))
                    {
                        lock (writeSync)
                        {
                            if (sources.Count > 1 && lastEmittedLabel != src.Label)
                            {
                                ansi.MarkupLineInterpolated($"[grey]── {src.Label} ──[/]");
                                lastEmittedLabel = src.Label;
                            }
                            ansi.Write(chunk);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Expected on Ctrl+C — let other pumps wind down too.
                }
            }, cancellationToken);
        }

        try
        {
            await Task.WhenAll(pumps).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C is the expected way to exit follow mode — exit cleanly.
        }
        return 0;
    }

    /// <summary>
    /// A single log file the <c>server logs</c> command will surface, with the
    /// human-readable label rendered above it as a section header.
    /// </summary>
    internal sealed record DaemonLogSource(string Label, string Path, Func<string, string?>? FindSuccessor = null);

    private const string DaemonLogPattern = DaemonPaths.DaemonLogFilePrefix + "*" + DaemonPaths.DaemonLogFileExtension;
    private const string SdkNativeLogPrefix = "foundry_local_";

    internal static async Task<IReadOnlyList<DaemonLogSource>> ResolveLogSourcesAsync(
        CancellationToken cancellationToken, Func<DaemonDiscoveryInfo, bool>? isDaemonLive = null)
    {
        var sources = new List<DaemonLogSource>(3);
        var logsDir = Path.GetFullPath(DaemonPaths.GetLogsDirectory());
        var legacyDir = Path.GetFullPath(DaemonPaths.GetLegacyLogsDirectory());
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var logDirectories = new[] { logsDir, legacyDir }.Distinct(pathComparer);
        var discovery = await DaemonDiscoveryFile.TryReadAsync(cancellationToken).ConfigureAwait(false);
        var daemonPath = ResolveDiscoveredDaemonLog(discovery?.LogFile);
        var configuredLog = FindLatestDaemonLog(logsDir);
        if (daemonPath is null)
        {
            daemonPath = configuredLog ?? FindLatestDaemonLog(legacyDir) ?? FindNewestLog(logDirectories, DaemonLogPattern);
        }
        else
        {
            configuredLog ??= FindNewestLog([logsDir], DaemonLogPattern);
            if (configuredLog is not null && !pathComparer.Equals(configuredLog, daemonPath)
                && IsAtLeastAsRecent(configuredLog, daemonPath) && !(isDaemonLive ?? IsDaemonLive)(discovery!))
            {
                daemonPath = configuredLog;
            }
        }

        if (daemonPath is not null)
        {
            // A running daemon rotates within its own directory, not into another profile.
            sources.Add(new DaemonLogSource("daemon", daemonPath,
                GetDaemonLogDate(daemonPath) is not null ? FindNextDaemonLog : null));
        }

        var daemonDirectory = Path.GetDirectoryName(daemonPath);
        var sdkFallbackDirectories = logDirectories.Where(directory => !pathComparer.Equals(directory, daemonDirectory));

        var sdkManaged = FindSdkLog("foundry*.log", IsSdkManagedLogName);
        if (sdkManaged is not null)
        {
            sources.Add(new DaemonLogSource("sdk (managed)", sdkManaged));
        }

        var sdkNative = (daemonDirectory is null ? null : FindNativeSdkLog([daemonDirectory]))
            ?? FindNativeSdkLog(sdkFallbackDirectories);
        if (sdkNative is not null)
        {
            sources.Add(new DaemonLogSource("sdk (native)", sdkNative,
                GetLogDate(sdkNative, SdkNativeLogPrefix) is not null
                    ? path => FindNextDatedLog(path, SdkNativeLogPrefix)
                    : null));
        }

        return sources;

        string? FindSdkLog(string pattern, Func<string, bool>? match = null)
            => (daemonDirectory is null ? null : FindNewestLog([daemonDirectory], pattern, match))
                ?? FindNewestLog(sdkFallbackDirectories, pattern, match);
    }

    private static string? ResolveDiscoveredDaemonLog(string? discoveredPath)
    {
        if (string.IsNullOrWhiteSpace(discoveredPath))
        {
            return null;
        }

        string path;
        try
        {
            path = Path.GetFullPath(discoveredPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        // daemon.json can still name the startup file after it has rotated or been pruned.
        return (GetDaemonLogDate(path) is not null ? FindLatestDaemonLog(Path.GetDirectoryName(path)!) : null)
            ?? (File.Exists(path) ? path : null);
    }

    private static bool IsAtLeastAsRecent(string candidate, string current)
    {
        var candidateDate = GetDaemonLogDate(candidate);
        var currentDate = GetDaemonLogDate(current);
        return candidateDate is not null && currentDate is not null
            ? candidateDate >= currentDate
            : File.GetLastWriteTimeUtc(candidate) >= File.GetLastWriteTimeUtc(current);
    }

    private static bool IsDaemonLive(DaemonDiscoveryInfo discovery)
    {
        // Check the process identity without connecting to (or starting) the daemon.
        try
        {
            using var process = Process.GetProcessById(discovery.ProcessId);
            return !process.HasExited
                && string.Equals(process.ProcessName, "foundrylocald", StringComparison.OrdinalIgnoreCase)
                && process.StartTime.ToUniversalTime() <= discovery.StartedAt.UtcDateTime;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static string? FindLatestDaemonLog(string directory)
        => GetDatedLogs(directory, DaemonPaths.DaemonLogFilePrefix).OrderByDescending(log => log.Date).FirstOrDefault().Path;

    private static string? FindNativeSdkLog(IEnumerable<string> directories)
        => directories.SelectMany(directory => GetDatedLogs(directory, SdkNativeLogPrefix))
            .OrderByDescending(log => log.Date)
            .FirstOrDefault().Path ?? FindNewestLog(directories, "foundry.core*.log");

    private static string? FindNextDaemonLog(string path)
        => FindNextDatedLog(path, DaemonPaths.DaemonLogFilePrefix);

    private static string? FindNextDatedLog(string path, string prefix)
    {
        var date = GetLogDate(path, prefix);
        return GetDatedLogs(Path.GetDirectoryName(path)!, prefix)
            .Where(log => log.Date > date)
            .OrderBy(log => log.Date)
            .FirstOrDefault().Path;
    }

    private static IEnumerable<(string Path, DateOnly Date)> GetDatedLogs(string directory, string prefix)
    {
        foreach (var file in GetLogFiles(directory, prefix + "*" + DaemonPaths.DaemonLogFileExtension))
        {
            if (GetLogDate(file.Name, prefix) is { } date)
            {
                yield return (file.FullName, date);
            }
        }
    }

    private static DateOnly? GetDaemonLogDate(string path)
        => GetLogDate(path, DaemonPaths.DaemonLogFilePrefix);

    private static DateOnly? GetLogDate(string path, string prefix)
    {
        var name = Path.GetFileName(path.AsSpan());
        var suffix = DaemonPaths.DaemonLogFileExtension;
        return name.Length > prefix.Length + suffix.Length
            && name.StartsWith(prefix, StringComparison.Ordinal)
            && name.EndsWith(suffix, StringComparison.Ordinal)
            && DateOnly.TryParseExact(name[prefix.Length..^suffix.Length], "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    private static string? FindNewestLog(IEnumerable<string> directories, string pattern, Func<string, bool>? match = null)
        => directories.SelectMany(directory => GetLogFiles(directory, pattern))
            .Where(f => match is null || match(f.Name))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;

    private static FileInfo[] GetLogFiles(string directory, string pattern)
    {
        try
        {
            return new DirectoryInfo(directory).GetFiles(pattern);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsSdkManagedLogName(string fileName)
    {
        // Match "foundry" then at least one digit then ".log". Excludes
        // "foundrylocald-..." (we own that file via the "daemon" category) and
        // "foundry.core..." (which has its own category).
        const string prefix = "foundry";
        const string suffix = ".log";
        if (fileName.Length <= prefix.Length + suffix.Length) return false;
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (!fileName.EndsWith(suffix, StringComparison.Ordinal)) return false;
        // All characters between "foundry" and ".log" must be digits. This
        // correctly excludes "foundry1x.log" and any other mixed-content name.
        return fileName[prefix.Length..^suffix.Length].All(char.IsAsciiDigit);
    }
}
