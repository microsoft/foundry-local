using System.Text.Json.Serialization;

namespace Foundry.Core.Daemon.Ipc.Contracts;

public sealed record IpcErrorPayload(
    [property: JsonPropertyName("hint")] string? Hint);