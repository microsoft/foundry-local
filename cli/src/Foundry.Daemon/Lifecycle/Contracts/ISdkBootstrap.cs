// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// Lifecycle abstraction for Foundry Local SDK startup and shutdown.
/// </summary>

using Foundry.Core.Daemon.Ipc.Contracts;

namespace Foundry.Daemon.Lifecycle.Contracts;

/// <summary>
/// Foundry Local SDK lifecycle abstraction.
/// </summary>
internal interface ISdkBootstrap : IAsyncDisposable
{
    /// <summary>Wraps <c>FoundryLocalManager.CreateAsync</c>.</summary>
    Task CreateAsync(CancellationToken ct);

    /// <summary>
    /// Wraps <c>DownloadAndRegisterEpsAsync</c> with progress streamed to
    /// <paramref name="progress"/>. The daemon marshals progress over the
    /// startup subscription stream.
    /// </summary>
    Task DownloadAndRegisterEpsAsync(IProgress<DaemonStartupEvent> progress, CancellationToken ct);

    /// <summary>Wraps <c>StartWebServiceAsync</c> (the SDK's external HTTP surface).</summary>
    Task StartWebServiceAsync(CancellationToken ct);

    /// <summary>Wraps <c>StopWebServiceAsync</c>. Idempotent.</summary>
    Task StopWebServiceAsync(CancellationToken ct);

    /// <summary>Reports the URLs the SDK web service is listening on (post-Start).</summary>
    string[] GetWebUrls();

    /// <summary>Foundry Local SDK package version.</summary>
    string SdkPackageVersion { get; }

    /// <summary>Foundry Local Runtime package version.</summary>
    string RuntimePackageVersion { get; }

    /// <summary>ONNX Runtime package version.</summary>
    string OrtPackageVersion { get; }

    /// <summary>ONNX Runtime GenAI package version.</summary>
    string OrtGenAiPackageVersion { get; }

    /// <summary>
    /// Detected Foundry Local native runtime version, if the SDK exposes one
    /// reliably at runtime.
    /// </summary>
    string? NativeRuntimeVersion { get; }

    /// <summary>
    /// Detected ONNX Runtime native version, if the SDK exposes one reliably at
    /// runtime.
    /// </summary>
    string? NativeOrtVersion { get; }
}
