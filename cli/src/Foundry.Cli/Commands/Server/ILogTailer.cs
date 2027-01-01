// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Server;

internal sealed record LogSnapshot(IReadOnlyList<string> Lines, long EndOffset);

/// <summary>
/// Test seam for <c>foundry server logs</c>. Production wiring uses
/// <see cref="FileLogTailer"/>; tests substitute an in-memory stub so the
/// command can be exercised without timing flakiness.
/// </summary>
internal interface ILogTailer
{
    /// <summary>
    /// Returns the last <paramref name="lines"/> physical lines of
    /// <paramref name="path"/> and the byte offset where the snapshot ends.
    /// </summary>
    Task<LogSnapshot> ReadLastLinesAsync(string path, int lines, CancellationToken cancellationToken);

    /// <summary>
    /// Streams bytes after the initial snapshot and, if there is a successor,
    /// starts the rotated file at byte zero after draining the current one.
    /// </summary>
    IAsyncEnumerable<string> FollowAsync(
        string path, long offset, Func<string, string?>? findSuccessor, CancellationToken cancellationToken);
}
