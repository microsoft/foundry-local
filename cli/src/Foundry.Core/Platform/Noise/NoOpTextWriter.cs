// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;

namespace Foundry.Core.Platform.Noise;

/// <summary>
/// <see cref="TextWriter"/> that discards every write. Used by noise suppressors as the
/// managed (layer 5) sink. Single shared instance — the writer is stateless.
/// </summary>
internal sealed class NoOpTextWriter : TextWriter
{
    public static readonly NoOpTextWriter Instance = new();

    private NoOpTextWriter() { }

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value) { }
    public override void Write(string? value) { }
    public override void Write(char[] buffer, int index, int count) { }
    public override void WriteLine() { }
    public override void WriteLine(string? value) { }
    public override void Flush() { }
}
