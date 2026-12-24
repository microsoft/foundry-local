// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// JSON output shape for <c>foundry transcribe --file &lt;path&gt; --output json</c>.
/// </summary>
/// <param name="Model">Resolved model id used for the transcription.</param>
/// <param name="File">Absolute path to the transcribed audio file.</param>
/// <param name="Text">Aggregated transcript text.</param>
/// <param name="Language">
/// Either the detected language reported by the model, or — when the
/// model does not report one — the language hint supplied via
/// <c>--language</c>. <see langword="null"/> when neither is available.
/// </param>
/// <param name="DurationSeconds">
/// Audio duration in seconds, when reported by the SDK.
/// <see langword="null"/> for models that do not surface a duration
/// (most live-streaming-capable models, plus some file-mode SDKs).
/// </param>
internal sealed record TranscribeCommandResponse(
    string Model,
    string File,
    string Text,
    string? Language,
    double? DurationSeconds);

/// <summary>
/// Source-generated JSON context for <c>transcribe --file</c>'s JSON
/// output mode. Native AOT cannot use reflection-based serialization
/// for this DTO so the source generator wires up the type info.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = true)]
[JsonSerializable(typeof(TranscribeCommandResponse))]
internal sealed partial class TranscribeCommandJsonContext : JsonSerializerContext
{
}
