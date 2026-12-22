// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundry.Core.Errors;

namespace Foundry.Core.Platform.Audio;

/// <summary>
/// Fallback <see cref="IMicrophoneCapture"/> for platforms without a working
/// capture implementation. <see cref="IsSupported"/> is always false and
/// <see cref="StartAsync"/> throws a typed <see cref="FoundryException"/> with
/// a platform-neutral hint pointing the user at the in-session <c>/add</c>
/// file fallback. The user-visible wording is funnelled through
/// <see cref="MicrophoneUnsupportedMessages"/> so it stays uniform across
/// every voice/transcribe call site.
/// </summary>
public sealed class UnsupportedMicrophoneCapture : IMicrophoneCapture
{
    /// <summary>Creates a fallback. The ctor accepts no OS label — the error message is platform-neutral.</summary>
    public UnsupportedMicrophoneCapture()
    {
    }

    /// <summary>
    /// Back-compat overload retained for callers that previously passed an OS
    /// label (now ignored). The user-visible error never names an OS.
    /// </summary>
    public UnsupportedMicrophoneCapture(string osName)
    {
        // Intentionally ignored: error wording is platform-neutral.
        _ = osName;
    }

    public bool IsSupported => false;

#pragma warning disable CS1998 // Async method lacks 'await' operators — interface requires IAsyncEnumerable.
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
        MicrophoneCaptureFormat format,
        int chunkMilliseconds,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        throw MicrophoneUnsupportedMessages.CreateException(MicrophoneUnsupportedHint.AddFile);
#pragma warning disable CS0162 // Unreachable code — required to satisfy iterator return type.
        yield break;
#pragma warning restore CS0162
    }
#pragma warning restore CS1998

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
