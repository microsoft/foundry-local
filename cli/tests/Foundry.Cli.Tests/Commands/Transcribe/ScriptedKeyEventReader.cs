// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Generic;
using Foundry.Cli.Commands.Transcribe.Input;

namespace Foundry.Cli.Tests.Commands.Transcribe;

/// <summary>
/// Test double for <see cref="IKeyEventReader"/>. Replays a scripted
/// sequence of <see cref="TranscribeKey"/>s and yields
/// <see cref="TranscribeKey.Eof"/> once the queue empties so loops always
/// terminate.
/// </summary>
internal sealed class ScriptedKeyEventReader : IKeyEventReader
{
    private readonly Queue<TranscribeKey> _keys = new();

    public ScriptedKeyEventReader(bool supportsKeyUp)
    {
        SupportsKeyUp = supportsKeyUp;
    }

    public bool SupportsKeyUp { get; }
    public int DisposeCalls { get; private set; }

    public void Enqueue(TranscribeKey key) => _keys.Enqueue(key);
    public void EnqueueChars(string text)
    {
        foreach (var c in text) _keys.Enqueue(TranscribeKey.Char(c));
    }

    public Task<TranscribeKey> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_keys.Count == 0)
        {
            return Task.FromResult(TranscribeKey.Eof);
        }
        return Task.FromResult(_keys.Dequeue());
    }

    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        return ValueTask.CompletedTask;
    }
}
