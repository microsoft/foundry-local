// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Daemon.Ipc.Contracts;

/// <summary>
/// Args for <c>audio.transcribe-file</c> (streaming op). The daemon emits
/// each transcription fragment as an <see cref="IpcStreamEvent"/> and
/// terminates with an empty <see cref="IpcResponse"/>.
/// </summary>
public sealed record AudioTranscribeFileArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId,
    [property: JsonPropertyName("file_path")] string FilePath,
    [property: JsonPropertyName("language")] string? Language = null);

/// <summary>
/// Args for <c>audio.live.open</c>. Returns a server-assigned session id
/// the client uses to address subsequent live ops.
/// </summary>
public sealed record AudioLiveOpenArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId,
    [property: JsonPropertyName("language")] string? Language = null);

/// <summary>Response for <c>audio.live.open</c>.</summary>
public sealed record AudioLiveOpenResponse(
    [property: JsonPropertyName("session_id")] string SessionId);

/// <summary>
/// Args for <c>audio.live.append</c>. <see cref="Pcm"/> is wire-encoded as
/// base64 by the System.Text.Json defaults; chunks are expected to be
/// small (~100 ms of 16 kHz mono PCM, i.e. a few KB).
/// </summary>
public sealed record AudioLiveAppendArgs(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("pcm")] byte[] Pcm);

/// <summary>Args for <c>audio.live.stop</c>.</summary>
public sealed record AudioLiveStopArgs(
    [property: JsonPropertyName("session_id")] string SessionId);

/// <summary>
/// Args for <c>audio.live.events</c> — a long-lived subscription on a
/// dedicated connection that streams a live session's transcription
/// events until the session is stopped or disposed.
/// </summary>
public sealed record AudioLiveEventsArgs(
    [property: JsonPropertyName("session_id")] string SessionId);

/// <summary>
/// Args for <c>audio.live.supported</c>. Probes whether the named model
/// supports a live (streaming) PCM transcription session, so the CLI can
/// route file-only models (e.g. whisper) through the file-mode capture
/// path instead.
/// </summary>
public sealed record AudioLiveSupportedArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId);

/// <summary>Response for <c>audio.live.supported</c>.</summary>
public sealed record AudioLiveSupportedResponse(
    [property: JsonPropertyName("is_supported")] bool IsSupported);
