using System.Text.Json.Serialization;

namespace Foundry.Cli.Commands.Models;

internal sealed class ModelRegistrationResponse
{
    public bool Success { get; init; } = true;
    public required string Id { get; init; }
    public required string Alias { get; init; }
    public required string Folder { get; init; }
    public required string Task { get; init; }
    public bool FilesCopied { get; init; }
    public bool FolderRetained { get; init; } = true;
    public required string NextCommand { get; init; }
}

internal sealed class ModelUnregistrationResponse
{
    public bool Success { get; init; } = true;
    public required IReadOnlyList<string> RemovedIds { get; init; }
    public bool FilesPreserved { get; init; } = true;
}

internal sealed class ModelUnregistrationFailureResponse
{
    public bool Success { get; init; }
    public required IReadOnlyList<string> RemovedIds { get; init; }
    public required string FailedId { get; init; }
    public required IReadOnlyList<string> NotAttemptedIds { get; init; }
    public bool FilesPreserved { get; init; } = true;
    public required ModelUnregistrationError Error { get; init; }
}

internal sealed class ModelUnregistrationError
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? Hint { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ModelRegistrationResponse))]
[JsonSerializable(typeof(ModelUnregistrationResponse))]
[JsonSerializable(typeof(ModelUnregistrationFailureResponse))]
internal partial class ModelRegistrationJsonContext : JsonSerializerContext
{
}