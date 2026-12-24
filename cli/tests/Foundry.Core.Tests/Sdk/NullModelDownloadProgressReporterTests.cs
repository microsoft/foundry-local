// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;

namespace Foundry.Core.Tests.Sdk;

public sealed class NullModelDownloadProgressReporterTests
{
    [Fact]
    public async Task TrackAsync_Invokes_Download_With_NoOp_Progress()
    {
        var reporter = new NullModelDownloadProgressReporter();
        IProgress<double>? captured = null;
        var ran = false;

        await reporter.TrackAsync("phi-4-mini", totalBytes: 1024L, progress =>
        {
            captured = progress;
            progress.Report(50d);
            ran = true;
            return Task.CompletedTask;
        });

        Assert.True(ran);
        Assert.NotNull(captured);
    }

    [Fact]
    public async Task TrackAsync_Rejects_Null_Download()
    {
        var reporter = new NullModelDownloadProgressReporter();
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => reporter.TrackAsync("phi-4-mini", totalBytes: null, download: null!));
    }
}
