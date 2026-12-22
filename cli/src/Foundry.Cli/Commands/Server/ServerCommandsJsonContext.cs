// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Cli.Commands.Server;

/// <summary>JSON envelope for <c>foundry server start --output json</c>.</summary>
internal sealed class ServerStartResponse
{
    public bool Running { get; init; }
    public IReadOnlyList<string> WebUrls { get; init; } = Array.Empty<string>();
    public int? Port { get; init; }
    public int? IdleTimeoutMinutes { get; init; }
}

/// <summary>JSON envelope for <c>foundry server status --output json</c>.</summary>
internal sealed class ServerStatusResponse
{
    public bool Running { get; init; }
    /// <summary>
    /// Lower-case state token: <c>"bootstrap"</c>, <c>"initializing"</c>,
    /// <c>"ready"</c>, <c>"stopping"</c>, <c>"failed"</c>, or
    /// <c>"not_running"</c> (the latter when no daemon process is listening).
    /// </summary>
    public string? State { get; init; }
    /// <summary>Set only when <see cref="State"/> is <c>"failed"</c>.</summary>
    public string? Diagnostic { get; init; }
    public int? Pid { get; init; }
    public IReadOnlyList<string>? WebUrls { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public string? Uptime { get; init; }
    public string? LogFile { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ServerStartResponse))]
[JsonSerializable(typeof(ServerStatusResponse))]
internal partial class ServerCommandsJsonContext : JsonSerializerContext
{
}
