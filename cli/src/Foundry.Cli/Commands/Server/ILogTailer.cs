// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Server;

/// <summary>
/// Test seam for <c>foundry server logs</c>. Production wiring uses
/// <see cref="FileLogTailer"/>; tests substitute an in-memory stub so the
/// command can be exercised without timing flakiness.
/// </summary>
internal interface ILogTailer
{
    /// <summary>
    /// Returns the last <paramref name="lines"/> physical lines of
    /// <paramref name="path"/>. If the file has fewer lines, returns all of
    /// them. <paramref name="lines"/> must be greater than zero.
    /// </summary>
    Task<IReadOnlyList<string>> ReadLastLinesAsync(string path, int lines, CancellationToken cancellationToken);

    /// <summary>
    /// Yields newline-terminated chunks appended to <paramref name="path"/>
    /// after the snapshot returned by <see cref="ReadLastLinesAsync"/>. Honours
    /// cancellation; intended for use behind the <c>--follow</c> flag.
    /// </summary>
    IAsyncEnumerable<string> FollowAsync(string path, CancellationToken cancellationToken);
}
