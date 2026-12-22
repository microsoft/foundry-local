// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Runtime.InteropServices;
using Foundry.Core.Platform.Process;

namespace Foundry.Core.Platform;

/// <summary>
/// macOS <see cref="IPlatformService"/>. Shells out via <c>pbcopy</c> (clipboard),
/// <c>sysctl</c> (CPU), <c>system_profiler</c> (GPU), and <c>open</c> (browser /
/// file explorer).
/// </summary>
public sealed class MacPlatformService : IPlatformService
{
    private readonly IProcessRunner _runner;

    public MacPlatformService()
        : this(new DefaultProcessRunner())
    {
    }

    internal MacPlatformService(IProcessRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
    }

    public string PlatformName => "macOS";

    public string? ReadClipboardText()
    {
        ProcessRunResult? result;
        try
        {
            result = _runner.TryRun("pbpaste", Array.Empty<string>(), timeoutMs: 2_000);
        }
        catch (TimeoutException exception)
        {
            throw new PlatformNotSupportedException(
                "pbpaste timed out while reading the clipboard; clipboard access is unavailable.",
                exception);
        }

        if (result is null)
        {
            throw new PlatformNotSupportedException("pbpaste is not available on this system.");
        }
        if (result.ExitCode != 0)
        {
            throw new PlatformNotSupportedException(
                $"pbpaste exited with code {result.ExitCode}. {result.StandardError.Trim()}".TrimEnd());
        }
        return result.StandardOutput;
    }

    public void CopyToClipboard(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // TryRun translates "tool missing" (Win32Exception / FileNotFoundException) into
        // null so we can surface the contract-defined PlatformNotSupportedException.
        var result = _runner.TryRun("pbcopy", Array.Empty<string>(), stdin: text);
        if (result is null)
        {
            throw new PlatformNotSupportedException(
                "pbcopy is not available on this system; clipboard support is unavailable.");
        }
        if (result.ExitCode != 0)
        {
            var err = string.IsNullOrWhiteSpace(result.StandardError) ? string.Empty : result.StandardError.Trim();
            throw new PlatformNotSupportedException(
                $"pbcopy exited with code {result.ExitCode}. {err}".TrimEnd());
        }
    }

    public CpuInfo GetCpuInfo()
    {
        var arch = RuntimeInformation.ProcessArchitecture.ToString();
        var brand = TrySysctl("machdep.cpu.brand_string") ?? "Unknown";
        var logical = TrySysctlInt("hw.logicalcpu") ?? Environment.ProcessorCount;
        var physical = TrySysctlInt("hw.physicalcpu") ?? 0;
        return new CpuInfo(brand, logical, physical, arch);
    }

    private string? TrySysctl(string name)
    {
        var result = _runner.TryRun("sysctl", new[] { "-n", name });
        if (result is null || result.ExitCode != 0) return null;
        var text = result.StandardOutput.Trim();
        return text.Length == 0 ? null : text;
    }

    private int? TrySysctlInt(string name)
    {
        var raw = TrySysctl(name);
        if (raw is null) return null;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static readonly string[] SystemProfilerDisplayArgs = { "SPDisplaysDataType" };

    public GpuInfo GetGpuInfo()
    {
        // `system_profiler SPDisplaysDataType` prints a colon-indented description.
        // We extract each "Chipset Model:" line as a GPU device name; "VRAM (Total):"
        // when present provides the dedicated memory.
        var result = _runner.TryRun("system_profiler", SystemProfilerDisplayArgs);
        if (result is null || result.ExitCode != 0)
        {
            return new GpuInfo(Array.Empty<GpuDeviceInfo>());
        }
        return new GpuInfo(ParseSystemProfiler(result.StandardOutput));
    }

    public NpuInfo GetNpuInfo()
    {
        // The Foundry Local SDK ships no execution provider that targets the
        // Apple Neural Engine, so reporting it here would imply an
        // acceleration path that no model variant can actually use. Return
        // empty until ANE-backed inference is supported.
        return new NpuInfo(Array.Empty<NpuDeviceInfo>());
    }

    internal static IReadOnlyList<GpuDeviceInfo> ParseSystemProfiler(string text)
    {
        var devices = new List<GpuDeviceInfo>();
        string? currentName = null;
        string? currentVendor = null;
        long? currentVram = null;

        void Flush()
        {
            if (currentName is not null)
            {
                devices.Add(new GpuDeviceInfo(currentName, currentVendor, currentVram));
            }
            currentName = null;
            currentVendor = null;
            currentVram = null;
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = colon + 1 < line.Length ? line[(colon + 1)..].Trim() : string.Empty;

            if (string.Equals(key, "Chipset Model", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                currentName = value;
            }
            else if (string.Equals(key, "Vendor", StringComparison.OrdinalIgnoreCase))
            {
                currentVendor = value.Length == 0 ? null : value;
            }
            else if (key.StartsWith("VRAM", StringComparison.OrdinalIgnoreCase))
            {
                currentVram = ParseVramBytes(value);
            }
        }
        Flush();
        return devices;
    }

    internal static long? ParseVramBytes(string value)
    {
        // Examples: "8 GB", "1536 MB", "1.5 GB"
        var tokens = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return null;
        if (!double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
        return tokens[1].ToUpperInvariant() switch
        {
            "GB" => (long)(n * 1024d * 1024d * 1024d),
            "MB" => (long)(n * 1024d * 1024d),
            "KB" => (long)(n * 1024d),
            _ => null,
        };
    }

    public MemoryInfo GetMemoryInfo()
    {
        var total = TrySysctlLong("hw.memsize") ?? 0;
        var pageSize = TrySysctlLong("hw.pagesize") ?? 4096;
        long available = 0;

        var vm = _runner.TryRun("vm_stat", Array.Empty<string>());
        if (vm is not null && vm.ExitCode == 0)
        {
            available = ParseVmStatAvailableBytes(vm.StandardOutput, pageSize);
        }

        if (total > 0)
        {
            return new MemoryInfo(total, available);
        }

        // Best-effort fallback so callers always get *some* value.
        return SystemInfoUtilities.GetGcMemoryInfoFallback();
    }

    private long? TrySysctlLong(string name)
    {
        var raw = TrySysctl(name);
        if (raw is null) return null;
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>
    /// Parses the page-count lines from <c>vm_stat</c> output and returns the
    /// approximate available memory in bytes (free + inactive × <paramref name="pageSize"/>).
    /// </summary>
    internal static long ParseVmStatAvailableBytes(string output, long pageSize)
    {
        long freePages = 0;
        long inactivePages = 0;

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = colon + 1 < line.Length ? line[(colon + 1)..].Trim().TrimEnd('.') : string.Empty;

            if (string.Equals(key, "Pages free", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out freePages);
            }
            else if (string.Equals(key, "Pages inactive", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out inactivePages);
            }
        }

        return (freePages + inactivePages) * pageSize;
    }

    public DiskInfo GetDiskInfo(string path) => SystemInfoUtilities.GetDiskInfo(path);

    public void OpenBrowser(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        _runner.Start("open", new[] { url }, useShellExecute: false);
    }

    public void OpenFileExplorer(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _runner.Start("open", new[] { path }, useShellExecute: false);
    }
}
