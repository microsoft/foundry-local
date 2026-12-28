// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;

namespace Foundry.Core.Tests.Sdk;

public sealed class NullEpDownloadProgressReporterTests
{
    [Fact]
    public async Task TrackAsync_Invokes_Download_With_NoOp_Callback()
    {
        var reporter = new NullEpDownloadProgressReporter();
        Action<string, double>? captured = null;
        var ran = false;

        await reporter.TrackAsync(
            new[] { "CUDAExecutionProvider", "QNNExecutionProvider" },
            cb =>
            {
                captured = cb;
                // The no-op callback must be safely invokable.
                cb("CUDAExecutionProvider", 42d);
                cb("QNNExecutionProvider", 100d);
                ran = true;
                return Task.CompletedTask;
            });

        Assert.True(ran);
        Assert.NotNull(captured);
    }

    [Fact]
    public async Task TrackAsync_Rejects_Null_Download()
    {
        var reporter = new NullEpDownloadProgressReporter();
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => reporter.TrackAsync(Array.Empty<string>(), null!));
    }
}
