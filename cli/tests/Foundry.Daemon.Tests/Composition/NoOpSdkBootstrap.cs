// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Daemon.Lifecycle.Contracts;

namespace Foundry.Daemon.Tests.Composition;

/// <summary>
/// Minimal in-memory <see cref="ISdkBootstrap"/> used by lifecycle and
/// composition tests. Production code wires up <c>SdkBootstrap</c>
/// (the real Foundry Local SDK adapter); this stub lets tests drive the
/// daemon lifecycle and IPC handler graph without spinning up the SDK.
/// </summary>
internal sealed class NoOpSdkBootstrap : ISdkBootstrap
{
    public string SdkPackageVersion => "0.0.0-stub";

    public string RuntimePackageVersion => "0.0.0-stub";

    public string OrtPackageVersion => "0.0.0-stub";

    public string OrtGenAiPackageVersion => "0.0.0-stub";

    public string? NativeRuntimeVersion => null;

    public string? NativeOrtVersion => null;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task CreateAsync(CancellationToken ct) => Task.CompletedTask;

    public Task DownloadAndRegisterEpsAsync(IProgress<DaemonStartupEvent> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        progress.Report(new DaemonStartupEvent
        {
            Kind = "ep-progress",
            State = Foundry.Core.Errors.DaemonState.Initializing,
            EpName = "execution providers",
            Percent = 100,
        });
        return Task.CompletedTask;
    }

    public Task StartWebServiceAsync(CancellationToken ct) => Task.CompletedTask;

    public Task StopWebServiceAsync(CancellationToken ct) => Task.CompletedTask;

    public string[] GetWebUrls() => Array.Empty<string>();
}
