// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Config;

/// <summary>
/// Persisted user configuration for the Foundry CLI. Lives at
/// <c>~/.foundry/config.json</c> by default (overridden by <c>FOUNDRYLOCAL_HOME</c>).
/// </summary>
/// <remarks>
/// <para>
/// Every property is nullable: a <c>null</c> value means "not set by the user"
/// — the resolver substitutes an environment variable, then a built-in default.
/// Storing nullables keeps the on-disk
/// representation minimal (unset keys are omitted via <see cref="JsonIgnoreCondition.WhenWritingNull"/>)
/// and lets <c>config reset</c> distinguish "explicit user value" from "default".
/// </para>
/// <para>
/// Properties are <c>{ get; set; }</c> rather than <c>init</c> so the
/// System.Text.Json source generator can populate them during deserialization
/// without any reflection — the project treats trim/AOT warnings as errors.
/// </para>
/// </remarks>
public sealed class FoundryConfig
{
    /// <summary>
    /// Built-in default for <see cref="ServerPort"/> when no other source supplies one.
    /// <c>0</c> means "let the OS pick an ephemeral port at bind time"; the
    /// bound port is then surfaced via <c>daemon.web-urls</c> / <c>daemon.json</c>
    /// and <c>foundry server status</c>.
    /// </summary>
    public const int DefaultServerPort = 0;

    /// <summary>Built-in default logging verbosity for daemon and SDK/Core logs.</summary>
    public const string DefaultLogLevel = "info";

    /// <summary>TCP port the local server binds to. Defaults to <see cref="DefaultServerPort"/>.</summary>
    [JsonPropertyName("server_port")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ServerPort { get; set; }

    /// <summary>Override directory for the model cache.</summary>
    [JsonPropertyName("cache_directory")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CacheDirectory { get; set; }

    /// <summary>Daemon idle timeout in minutes. <c>null</c> and <c>0</c> both disable it.</summary>
    [JsonPropertyName("idle_timeout_minutes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? IdleTimeoutMinutes { get; set; }

    /// <summary>Logging verbosity for daemon and SDK/Core logs.</summary>
    [JsonPropertyName("log_level")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LogLevel { get; set; }

    /// <summary>Returns a shallow copy. Used by <c>ConfigService.Load</c> to hand callers a mutable snapshot.</summary>
    public FoundryConfig Clone() => new()
    {
        ServerPort = ServerPort,
        CacheDirectory = CacheDirectory,
        IdleTimeoutMinutes = IdleTimeoutMinutes,
        LogLevel = LogLevel,
    };
}
