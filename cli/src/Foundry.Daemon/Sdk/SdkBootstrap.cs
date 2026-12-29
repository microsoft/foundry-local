// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Versioning;
using Foundry.Daemon.Lifecycle.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Sdk;

internal sealed class SdkBootstrap : ISdkBootstrap
{
    private readonly IFoundryManagerFactory _managerFactory;
    private readonly IEpRegistrar _epRegistrar;
    private readonly ILogger<SdkBootstrap> _logger;

    public SdkBootstrap(
        IFoundryManagerFactory managerFactory,
        IEpRegistrar epRegistrar,
        ILogger<SdkBootstrap>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(managerFactory);
        ArgumentNullException.ThrowIfNull(epRegistrar);
        _managerFactory = managerFactory;
        _epRegistrar = epRegistrar;
        _logger = logger ?? NullLogger<SdkBootstrap>.Instance;
    }

    public string SdkPackageVersion => ComponentVersionManifest.SdkPackageVersion;
    public string RuntimePackageVersion => ComponentVersionManifest.RuntimePackageVersion;
    public string OrtPackageVersion => ComponentVersionManifest.OrtPackageVersion;
    public string OrtGenAiPackageVersion => ComponentVersionManifest.OrtGenAiPackageVersion;
    public string? NativeRuntimeVersion => ComponentVersionManifest.NativeRuntimeVersion;
    public string? NativeOrtVersion => ComponentVersionManifest.NativeOrtVersion;

    public async Task CreateAsync(CancellationToken ct)
    {
        _ = await _managerFactory.GetAsync(ct).ConfigureAwait(false);
    }

    public async Task DownloadAndRegisterEpsAsync(IProgress<DaemonStartupEvent> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        // EP work is the SDK's responsibility on every platform. On hosts with
        // nothing installable the SDK's DiscoverEps() naturally returns an
        // empty (or fully-registered) list — we no longer short-circuit on
        // !OperatingSystem.IsWindows() here.
        var infos = await _epRegistrar.DiscoverEpsAsync(ct).ConfigureAwait(false);
        var pending = new List<string>(infos.Count);
        for (var i = 0; i < infos.Count; i++)
        {
            if (!infos[i].IsRegistered)
            {
                pending.Add(infos[i].Name);
            }
        }

        var pendingArray = pending.ToArray();
        ReportEpList(progress, pendingArray);

        EpRegistrationResult result;
        string[] requestedNames;
        if (pendingArray.Length == 0)
        {
            // Preserve the existing "ping the SDK with the parameterless
            // overload" behavior (matches the prior Windows fast-path); the
            // SDK can no-op or do bookkeeping internally. No synthetic
            // ep-progress 100% event — the daemon transitions to Ready in
            // DaemonStartup.RunAsync independently of EP progress.
            result = await _epRegistrar.DownloadAndRegisterEpsAsync(ct).ConfigureAwait(false);
            requestedNames = infos
                .Select(info => info.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        else
        {
            result = await _epRegistrar.DownloadAndRegisterEpsAsync(
                pendingArray,
                (epName, percentComplete) => ReportEpProgress(progress, epName, percentComplete),
                ct).ConfigureAwait(false);
            requestedNames = pendingArray;
        }

        var registeredAfter = await _epRegistrar.DiscoverEpsAsync(ct).ConfigureAwait(false);
        var registeredNames = registeredAfter
            .Where(info => info.IsRegistered)
            .Select(info => info.Name)
            .ToHashSet(StringComparer.Ordinal);
        var missingNames = requestedNames
            .Where(name => !registeredNames.Contains(name))
            .ToArray();

        if (!result.Success || missingNames.Length > 0)
        {
            var message = GetEpRegistrationFailureMessage(result, missingNames);
            var unavailableNames = result.FailedEps.Concat(missingNames).ToArray();
            // An attributable provider failure need not prevent startup.
            if (!result.Success && unavailableNames.Length > 0 &&
                unavailableNames.All(name =>
                    !string.IsNullOrWhiteSpace(name) &&
                    requestedNames.Contains(name, StringComparer.Ordinal)))
            {
                _logger.LogWarning(
                    "{Diagnostic} Continuing without {UnavailableProviders}; available execution providers can still be used. " +
                    "Check 'foundry server logs' for execution-provider runtime diagnostics.",
                    message,
                    string.Join(", ", unavailableNames.Distinct(StringComparer.Ordinal)));
                return;
            }

            throw new FoundryException(
                ErrorCode.InternalError,
                message,
                "Check 'foundry server logs' for execution-provider diagnostics, then retry 'foundry server restart'.");
        }
    }

    public async Task StartWebServiceAsync(CancellationToken ct)
    {
        var manager = await _managerFactory.GetAsync(ct).ConfigureAwait(false);
        await manager.StartWebServiceAsync(ct).ConfigureAwait(false);
    }

    internal async Task WaitForShutdownRequestAsync(CancellationToken ct)
    {
        var manager = await _managerFactory.GetAsync(ct).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (!manager.IsShutdownRequested)
        {
            await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task StopWebServiceAsync(CancellationToken ct)
    {
        var manager = await _managerFactory.GetAsync(ct).ConfigureAwait(false);
        await manager.StopWebServiceAsync(ct).ConfigureAwait(false);
    }

    public string[] GetWebUrls()
    {
        var managerTask = _managerFactory.GetAsync(CancellationToken.None);
        if (!managerTask.IsCompletedSuccessfully)
        {
            return Array.Empty<string>();
        }

        return managerTask.Result.Urls ?? Array.Empty<string>();
    }

    public ValueTask DisposeAsync() => _managerFactory.DisposeAsync();

    private static void ReportEpProgress(IProgress<DaemonStartupEvent> progress, string? epName, double percent)
        => progress.Report(new DaemonStartupEvent
        {
            Kind = "ep-progress",
            State = DaemonState.Initializing,
            EpName = string.IsNullOrWhiteSpace(epName) ? "execution providers" : epName,
            Percent = percent,
        });

    private static void ReportEpList(IProgress<DaemonStartupEvent> progress, string[] epNames)
        => progress.Report(new DaemonStartupEvent
        {
            Kind = "ep-list",
            State = DaemonState.Initializing,
            EpNames = epNames,
        });

    private static string GetEpRegistrationFailureMessage(
        EpRegistrationResult result,
        IReadOnlyList<string> missingNames)
    {
        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.Status))
        {
            details.Add($"Status: {result.Status}");
        }

        var failedNames = result.FailedEps
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (failedNames.Length > 0)
        {
            details.Add($"Failed: {string.Join(", ", failedNames)}");
        }

        if (missingNames.Count > 0)
        {
            details.Add($"Still unregistered: {string.Join(", ", missingNames)}");
        }

        var diagnostic = details.Count == 0
            ? string.Empty
            : $" {string.Join(". ", details)}.";
        return $"Execution provider registration did not complete successfully.{diagnostic}";
    }
}
