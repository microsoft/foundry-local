// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Foundry.Core.Config;
using Foundry.Core.Errors;

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Optional CLI-supplied arguments forwarded to <c>foundrylocald</c> when the
/// gateway has to spawn a fresh daemon. Honoured only on the spawning CLI
/// process — if the daemon is already running, the existing process owns its
/// own configuration and these values are ignored.
/// </summary>
/// <param name="Port">
/// Optional <c>--port</c>. When non-null, forwarded to the daemon as
/// <c>--port &lt;value&gt;</c>; the daemon binds the SDK web service to that
/// TCP port.
/// </param>
/// <param name="IdleTimeout">
/// Optional <c>--idle-timeout</c>. When non-null and positive, forwarded to
/// the daemon as <c>--idle-timeout &lt;minutes&gt;</c>; the daemon
/// auto-shuts down after the configured quiet period.
/// </param>
/// <param name="CacheDirectory">
/// Optional <c>--cache-directory</c>. When non-empty, forwarded to the daemon
/// before SDK initialization so <c>Configuration.ModelCacheDir</c> is fixed for
/// the lifetime of that daemon process. Relative paths are resolved in the CLI.
/// </param>
/// <param name="LogLevel">
/// Optional <c>--log-level</c>. When non-empty, forwarded to the daemon as
/// <c>--log-level &lt;value&gt;</c>; the daemon applies it to daemon logging and
/// SDK/Core configuration for this process lifetime.
/// </param>
public sealed record DaemonSpawnOptions(
    int? Port = null,
    TimeSpan? IdleTimeout = null,
    string? CacheDirectory = null,
    string? LogLevel = null)
{
    /// <summary>
    /// Builds the argv tail to pass to the daemon. Returns an empty list when
    /// no overrides are set so the gateway's spawn path stays branch-free.
    /// </summary>
    public IReadOnlyList<string> BuildArguments()
    {
        if (Port is null
            && (IdleTimeout is null || IdleTimeout <= TimeSpan.Zero)
            && string.IsNullOrWhiteSpace(CacheDirectory)
            && string.IsNullOrWhiteSpace(LogLevel))
        {
            return Array.Empty<string>();
        }

        var args = new List<string>(8);
        if (Port is { } port)
        {
            args.Add("--port");
            args.Add(port.ToString(CultureInfo.InvariantCulture));
        }
        if (IdleTimeout is { } idle && idle > TimeSpan.Zero)
        {
            // Wire format is integer minutes — the daemon's --idle-timeout is
            // typed as int? minutes. Round to nearest to avoid surprises when
            // callers pass a TimeSpan with sub-minute precision.
            var minutes = (int)Math.Round(idle.TotalMinutes, MidpointRounding.AwayFromZero);
            if (minutes <= 0)
            {
                minutes = 1;
            }
            args.Add("--idle-timeout");
            args.Add(minutes.ToString(CultureInfo.InvariantCulture));
        }
        if (!string.IsNullOrWhiteSpace(CacheDirectory))
        {
            args.Add("--cache-directory");
            args.Add(ResolveCacheDirectory(CacheDirectory));
        }
        if (!string.IsNullOrWhiteSpace(LogLevel))
        {
            args.Add("--log-level");
            args.Add(ConfigValueParser.ParseLogLevel(LogLevel));
        }
        return args;
    }

    private static string ResolveCacheDirectory(string directory)
    {
        try
        {
            return Path.IsPathFullyQualified(directory) ? directory : Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "The configured cache directory path is invalid.",
                hint: "Set cache-directory to a valid directory path and retry.",
                innerException: ex);
        }
    }
}
