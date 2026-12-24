// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Foundry.Cli.Commands.Cache;
using Foundry.Cli.Commands.Server;
using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Platform;
using Foundry.Core.Sdk;
using Foundry.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Diagnostics;

internal static class DiagnosticsCollector
{
    public static async Task<DiagnosticsReport> CollectAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);

        var warnings = new List<string>();
        var platform = services.GetRequiredService<IPlatformService>();
        var server = services.GetRequiredService<IServerService>();
        var catalog = services.GetRequiredService<IModelCatalogService>();
        var version = services.GetService<IVersionService>();

        var cpu = platform.GetCpuInfo();
        var gpu = platform.GetGpuInfo();
        var npu = platform.GetNpuInfo();
        var memory = platform.GetMemoryInfo();
        var disk = GetDiskInfo(platform, services, warnings);
        AddGpuWarnings(gpu, warnings);

        var status = await server.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var discovery = status.Running
            ? await DaemonDiscoveryFile.TryReadAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var webUrls = status.Urls.Count > 0 ? status.Urls : (discovery?.WebUrls ?? Array.Empty<string>());
        var sdkPackageVersion = discovery?.SdkPackageVersion
            ?? discovery?.SdkVersion
            ?? BundledRuntimeVersions.SdkPackage;
        var runtimePackageVersion = discovery?.RuntimePackageVersion
            ?? discovery?.FoundryLocalRuntimeVersion
            ?? discovery?.FoundryLocalCoreVersion
            ?? BundledRuntimeVersions.RuntimePackage;
        var ortPackageVersion = discovery?.OrtPackageVersion
            ?? discovery?.OrtVersion
            ?? BundledRuntimeVersions.OrtPackage;
        var ortGenAiPackageVersion = discovery?.OrtGenAiPackageVersion
            ?? discovery?.OrtGenAiVersion
            ?? BundledRuntimeVersions.OrtGenAiPackage;

        // Canonical native versions carry native evidence only. They are never
        // backfilled from legacy aliases or package versions — a null here means
        // "no native version was detected", which is materially different from
        // "the package we shipped is 2.0.1".
        var nativeRuntimeVersion = discovery?.NativeRuntimeVersion ?? BundledRuntimeVersions.NativeRuntime;
        var nativeOrtVersion = discovery?.NativeOrtVersion ?? BundledRuntimeVersions.NativeOrt;

        var available = status.Running
            ? await TryCountAsync(() => catalog.ListVariantsAsync(cancellationToken: cancellationToken), "available variants", warnings).ConfigureAwait(false)
            : (Success: (bool?)null, Count: (int?)null);
        var loaded = status.Running
            ? await TryCountAsync(() => catalog.ListLoadedAsync(cancellationToken), "loaded models", warnings).ConfigureAwait(false)
            : (Success: (bool?)null, Count: (int?)null);
        var cached = status.Running
            ? await TryCountAsync(() => catalog.ListCachedAsync(cancellationToken: cancellationToken), "cached models", warnings).ConfigureAwait(false)
            : (Success: (bool?)null, Count: (int?)null);

        return new DiagnosticsReport
        {
            System = new SystemDiagnosticsSection
            {
                OperatingSystem = RuntimeInformation.OSDescription,
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                DotNet = RuntimeInformation.FrameworkDescription,
                Cpu = cpu.Name,
                LogicalCores = cpu.LogicalCores,
                PhysicalCores = cpu.PhysicalCores <= 0 ? null : cpu.PhysicalCores,
                Gpus = gpu.Devices.Select(d => new GpuDiagnosticsItem
                {
                    Name = d.Name,
                    Vendor = d.Vendor,
                    VideoMemoryBytes = d.VideoMemoryBytes,
                }).ToArray(),
                Npus = npu.Devices.Select(d => new NpuDiagnosticsItem
                {
                    Name = d.Name,
                    Vendor = d.Vendor,
                }).ToArray(),
                TotalMemoryBytes = memory.TotalBytes,
                AvailableMemoryBytes = memory.AvailableBytes,
                DiskPath = disk.Path,
                DiskTotalBytes = disk.TotalBytes,
                DiskFreeBytes = disk.FreeBytes,
            },
            Service = new ServiceDiagnosticsSection
            {
                State = ServerCommandTree.StateToken(status.State),
                Ready = status.Running,
                Diagnostic = status.Diagnostic,
                WebUrls = status.Running ? webUrls : Array.Empty<string>(),
                CliVersion = version?.GetVersion() ?? BundledRuntimeVersions.Cli,
                DaemonVersion = discovery?.DaemonVersion ?? BundledRuntimeVersions.Daemon,
                ProtocolVersion = discovery?.ProtocolVersion ?? BundledRuntimeVersions.Protocol,
                SdkPackageVersion = sdkPackageVersion,
                RuntimePackageVersion = runtimePackageVersion,
                OrtPackageVersion = ortPackageVersion,
                OrtGenAiPackageVersion = ortGenAiPackageVersion,
                NativeRuntimeVersion = nativeRuntimeVersion,
                NativeOrtVersion = nativeOrtVersion,

                // Legacy aliases are explicitly package-valued for backward
                // compatibility. They must never feed the canonical native fields.
                FoundryLocalSdkVersion = sdkPackageVersion,
                FoundryLocalRuntimeVersion = runtimePackageVersion,
                FoundryLocalCoreVersion = runtimePackageVersion,
                OrtVersion = ortPackageVersion,
                OrtGenAiVersion = ortGenAiPackageVersion,
            },
            Models = new ModelDiagnosticsSection
            {
                Available = available.Count,
                Loaded = loaded.Count,
                Cached = cached.Count,
            },
            Connectivity = new ConnectivityDiagnosticsSection
            {
                LocalServiceReachable = status.Running,
                ModelRegistryReachable = available.Success,
            },
            Warnings = warnings,
        };
    }

    private static string ResolveCachePath(IServiceProvider services)
    {
        var config = services.GetService<IConfigService>();
        var paths = services.GetService<IConfigPathProvider>();
        if (config is not null && paths is not null)
        {
            return CacheDirectoryService.GetEffectiveCacheDirectory(config, paths);
        }

        return CacheDirectoryService.GetDefaultCacheDirectory(
            new DefaultConfigPathProvider(ProcessEnvironmentReader.Instance));
    }

    private static DiskInfo GetDiskInfo(
        IPlatformService platform,
        IServiceProvider services,
        List<string> warnings)
    {
        try
        {
            var cachePath = ResolveCachePath(services);
            return platform.GetDiskInfo(cachePath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Unable to query disk information for the model cache: {ex.Message}"));
            return new DiskInfo("unknown", 0, 0);
        }
    }

    private static async Task<(bool? Success, int? Count)> TryCountAsync<T>(
        Func<Task<IReadOnlyList<T>>> operation,
        string label,
        List<string> warnings)
    {
        try
        {
            return (true, (await operation().ConfigureAwait(false)).Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Unable to query {label}: {ex.Message}"));
            return (false, null);
        }
    }

    private static void AddGpuWarnings(GpuInfo gpu, List<string> warnings)
    {
        foreach (var device in gpu.Devices)
        {
            if (IsAdrenoGpu(device))
            {
                warnings.Add("Qualcomm Adreno GPU detected. If acceleration fails, try a CPU model variant or update the GPU driver.");
                return;
            }
        }
    }

    // Vendor/name strings differ markedly across platforms:
    //   Windows WMI:        "Qualcomm(R) Adreno(TM) X1-85 GPU" / "Qualcomm Technologies, Inc."
    //   Linux lspci:        "Qualcomm Adreno GPU"             / "Qualcomm"
    //   macOS sysprofiler:  e.g. "Apple M3 Pro"                / "Apple"
    // Normalize by stripping parentheticals (e.g. "(R)", "(TM)"), lowercasing,
    // and collapsing whitespace before substring-matching, so the heuristic
    // fires consistently on any host that reports an Adreno adapter.
    internal static bool IsAdrenoGpu(GpuDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var haystack = NormalizeGpuText(device.Name + " " + (device.Vendor ?? string.Empty));
        return haystack.Contains("qualcomm", StringComparison.Ordinal)
            && haystack.Contains("adreno", StringComparison.Ordinal);
    }

    private static string NormalizeGpuText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        var depth = 0;
        var lastWasSpace = true;
        foreach (var raw in value)
        {
            if (raw == '(')
            {
                depth++;
                continue;
            }
            if (raw == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }
                continue;
            }
            if (depth > 0)
            {
                continue;
            }

            var ch = char.IsWhiteSpace(raw) ? ' ' : char.ToLowerInvariant(raw);
            if (ch == ' ')
            {
                if (lastWasSpace)
                {
                    continue;
                }
                lastWasSpace = true;
            }
            else
            {
                lastWasSpace = false;
            }
            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }
}
