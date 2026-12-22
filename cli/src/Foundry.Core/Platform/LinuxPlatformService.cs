// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundry.Core.Platform.Process;

namespace Foundry.Core.Platform;

/// <summary>
/// Linux <see cref="IPlatformService"/>. Detects the available clipboard helper at
/// runtime (preferring <c>wl-copy</c> on Wayland, then <c>xclip</c>, then <c>xsel</c>).
/// CPU info is parsed from <c>/proc/cpuinfo</c>; GPU info from domain-qualified
/// <c>lspci -D -mm</c>, NVIDIA's <c>nvidia-smi</c>, and DRM sysfs; URLs and paths
/// open via <c>xdg-open</c>.
/// </summary>
public sealed class LinuxPlatformService : IPlatformService
{
    private static readonly IReadOnlyList<ClipboardTool> ClipboardTools = new ClipboardTool[]
    {
        new("wl-copy", Array.Empty<string>()),
        new("xclip", new[] { "-selection", "clipboard" }),
        new("xsel", new[] { "--clipboard", "--input" }),
    };
    private static readonly IReadOnlyList<ClipboardTool> ClipboardReadTools = new ClipboardTool[]
    {
        new("wl-paste", new[] { "--no-newline" }),
        new("xclip", new[] { "-selection", "clipboard", "-out" }),
        new("xsel", new[] { "--clipboard", "--output" }),
    };

    private readonly IProcessRunner _runner;
    private readonly IFileSystemReader _files;

    public LinuxPlatformService()
        : this(new DefaultProcessRunner(), new DefaultFileSystemReader())
    {
    }

    internal LinuxPlatformService(IProcessRunner runner, IFileSystemReader files)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(files);
        _runner = runner;
        _files = files;
    }

    public string PlatformName => "Linux";

    public string? ReadClipboardText()
    {
        var attempted = false;
        string? lastFailure = null;
        foreach (var tool in ClipboardReadTools)
        {
            ProcessRunResult? result;
            try
            {
                result = _runner.TryRun(tool.FileName, tool.Arguments, timeoutMs: 2_000);
            }
            catch (TimeoutException)
            {
                attempted = true;
                lastFailure = $"{tool.FileName} timed out.";
                continue;
            }
            if (result is null)
            {
                continue;
            }
            attempted = true;
            if (result.ExitCode == 0)
            {
                return result.StandardOutput;
            }
            lastFailure = $"{tool.FileName} exited with code {result.ExitCode}. {result.StandardError.Trim()}".TrimEnd();
        }
        throw new PlatformNotSupportedException(
            attempted ? $"All clipboard readers failed. {lastFailure}" :
                "No clipboard reader found. Install wl-clipboard, xclip, or xsel.");
    }

    public void CopyToClipboard(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var anyToolPresent = false;
        string? lastFailureTool = null;
        int? lastFailureExitCode = null;
        string? lastFailureStderr = null;

        foreach (var tool in ClipboardTools)
        {
            var result = _runner.TryRun(tool.FileName, tool.Arguments, stdin: text);
            if (result is null)
            {
                // Tool not installed — try the next one.
                continue;
            }

            anyToolPresent = true;
            if (result.ExitCode == 0)
            {
                return;
            }

            // Tool exists but exited non-zero — record its failure and try the next.
            // We don't stop here because a different helper may succeed (e.g. xclip
            // returning 1 because no DISPLAY is set, but wl-copy works on Wayland).
            lastFailureTool = tool.FileName;
            lastFailureExitCode = result.ExitCode;
            lastFailureStderr = string.IsNullOrWhiteSpace(result.StandardError)
                ? null
                : result.StandardError.Trim();
        }

        if (anyToolPresent && lastFailureTool is not null)
        {
            throw new PlatformNotSupportedException(
                $"All available clipboard helpers failed. Last attempt: '{lastFailureTool}' " +
                $"exited with code {lastFailureExitCode}. {lastFailureStderr}".TrimEnd());
        }

        throw new PlatformNotSupportedException(
            "No clipboard helper found. Install one of: wl-clipboard (wl-copy), xclip, xsel.");
    }

    public CpuInfo GetCpuInfo()
    {
        var arch = RuntimeInformation.ProcessArchitecture.ToString();
        var content = _files.TryReadAllText("/proc/cpuinfo");
        if (string.IsNullOrEmpty(content))
        {
            return new CpuInfo("Unknown", Environment.ProcessorCount, 0, arch);
        }
        return ParseProcCpuInfo(content, arch);
    }

    internal static CpuInfo ParseProcCpuInfo(string content, string architecture)
    {
        // /proc/cpuinfo lists one stanza per logical processor. We sum logical
        // processors, take the first "model name" we see, and derive physical core
        // count from the unique (physical id, core id) pairs (or fall back to
        // "cpu cores" when those keys are absent).
        var logical = 0;
        string? modelName = null;
        var pairs = new HashSet<string>();
        var cpuCoresFallback = 0;
        string? currentPhysicalId = null;
        string? currentCoreId = null;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                if (currentPhysicalId is not null && currentCoreId is not null)
                {
                    pairs.Add($"{currentPhysicalId}:{currentCoreId}");
                }
                currentPhysicalId = null;
                currentCoreId = null;
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Trim();
            var value = colon + 1 < line.Length ? line[(colon + 1)..].Trim() : string.Empty;

            switch (key)
            {
                case "processor":
                    logical++;
                    break;
                case "model name":
                    modelName ??= value;
                    break;
                case "Hardware":
                case "Model":
                    // ARM boards (Raspberry Pi, etc.) often use these instead of "model name".
                    modelName ??= value;
                    break;
                case "physical id":
                    currentPhysicalId = value;
                    break;
                case "core id":
                    currentCoreId = value;
                    break;
                case "cpu cores":
                    if (int.TryParse(value, out var cc)) cpuCoresFallback = Math.Max(cpuCoresFallback, cc);
                    break;
            }
        }

        // Flush trailing stanza if file didn't end with a blank line.
        if (currentPhysicalId is not null && currentCoreId is not null)
        {
            pairs.Add($"{currentPhysicalId}:{currentCoreId}");
        }

        var physical = pairs.Count > 0 ? pairs.Count : cpuCoresFallback;
        if (logical == 0) logical = Environment.ProcessorCount;

        return new CpuInfo(modelName ?? "Unknown", logical, physical, architecture);
    }

    private static readonly string[] LspciMachineReadableArgs = { "-D", "-mm" };
    private static readonly string[] NvidiaMemoryArgs =
    {
        "--query-gpu=pci.bus_id,name,memory.total",
        "--format=csv,noheader,nounits",
    };

    public GpuInfo GetGpuInfo()
    {
        // lspci -mm machine-readable output. VGA/3D/Display class items represent GPUs.
        var result = _runner.TryRun("lspci", LspciMachineReadableArgs);
        if (result is null || result.ExitCode != 0)
        {
            return new GpuInfo(Array.Empty<GpuDeviceInfo>());
        }
        var devices = ParseLspci(result.StandardOutput);
        var nvidiaMemory = GetNvidiaMemory(devices);
        if (devices.Count == 0 && nvidiaMemory.Count > 0)
        {
            return new GpuInfo(nvidiaMemory.Values
                .Select(gpu => new GpuDeviceInfo(gpu.Name, "NVIDIA", gpu.MemoryBytes))
                .ToArray());
        }

        return new GpuInfo(EnrichGpuMemory(result.StandardOutput, devices, nvidiaMemory));
    }

    public NpuInfo GetNpuInfo()
    {
        // Linux NPU enumeration is highly fragmented across vendor-specific kernel
        // drivers (Hexagon QRTR, Intel VPU, AMD XDNA, Habana) and there is no
        // single well-supported user-space API. Returning empty is the honest
        // answer today; the diagnostics table simply omits the NPU row.
        return new NpuInfo(Array.Empty<NpuDeviceInfo>());
    }

    internal static IReadOnlyList<GpuDeviceInfo> ParseLspci(string text)
    {
        var devices = new List<GpuDeviceInfo>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0) continue;

            // Format: <slot> "<class>" "<vendor>" "<device>" ...
            var fields = SplitLspciFields(line);
            if (fields.Count < 4) continue;

            var classDescription = fields[1];
            if (classDescription.IndexOf("VGA", StringComparison.OrdinalIgnoreCase) < 0
                && classDescription.IndexOf("3D", StringComparison.OrdinalIgnoreCase) < 0
                && classDescription.IndexOf("Display", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            var vendor = fields[2];
            var name = fields[3];
            devices.Add(new GpuDeviceInfo(name, string.IsNullOrWhiteSpace(vendor) ? null : vendor, null));
        }
        return devices;
    }

    private IReadOnlyList<GpuDeviceInfo> EnrichGpuMemory(
        string lspciOutput,
        IReadOnlyList<GpuDeviceInfo> devices,
        IReadOnlyDictionary<string, NvidiaGpuInfo> nvidiaMemory)
    {
        var slots = ParseGpuSlots(lspciOutput);
        var enriched = new List<GpuDeviceInfo>(devices.Count);
        for (var i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            long? memory = i < slots.Count && nvidiaMemory.TryGetValue(slots[i], out var nvidiaGpu)
                ? nvidiaGpu.MemoryBytes
                : i < slots.Count ? ReadDriVramBytes(slots[i]) : null;
            enriched.Add(device with { VideoMemoryBytes = memory });
        }

        return enriched;
    }

    private IReadOnlyDictionary<string, NvidiaGpuInfo> GetNvidiaMemory(IReadOnlyList<GpuDeviceInfo> devices)
    {
        if (devices.Count > 0 && !devices.Any(d =>
            d.Vendor?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true
            || d.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)))
        {
            return new Dictionary<string, NvidiaGpuInfo>(StringComparer.OrdinalIgnoreCase);
        }

        var result = _runner.TryRun(
            "nvidia-smi",
            NvidiaMemoryArgs);
        if (result is null || result.ExitCode != 0)
        {
            return new Dictionary<string, NvidiaGpuInfo>(StringComparer.OrdinalIgnoreCase);
        }

        var memory = new Dictionary<string, NvidiaGpuInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in result.StandardOutput.Split('\n'))
        {
            var parts = line.Split(',', 3);
            if (parts.Length == 3
                && long.TryParse(parts[2].Trim(), out var megabytes)
                && megabytes > 0)
            {
                memory[NormalizePciId(parts[0])] = new NvidiaGpuInfo(
                    parts[1].Trim(),
                    checked(megabytes * 1024 * 1024));
            }
        }

        return memory;
    }

    private static string NormalizePciId(string value)
    {
        var parts = value.Trim().Split(':', 3);
        return parts.Length == 3
            ? $"0000:{parts[1]}:{parts[2]}".ToUpperInvariant()
            : parts.Length == 2
                ? $"0000:{parts[0]}:{parts[1]}".ToUpperInvariant()
                : value.Trim().ToUpperInvariant();
    }

    private long? ReadDriVramBytes(string slot)
    {
        var value = _files.TryReadAllText($"/sys/bus/pci/devices/{slot}/mem_info_vram_total");
        return long.TryParse(value?.Trim(), out var bytes) && bytes > 0 ? bytes : null;
    }

    private static List<string> ParseGpuSlots(string text)
    {
        var slots = new List<string>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0) continue;
            var fields = SplitLspciFields(line);
            if (fields.Count < 4) continue;
            var classDescription = fields[1];
            if (classDescription.IndexOf("VGA", StringComparison.OrdinalIgnoreCase) < 0
                && classDescription.IndexOf("3D", StringComparison.OrdinalIgnoreCase) < 0
                && classDescription.IndexOf("Display", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }
            slots.Add(NormalizePciId(fields[0]));
        }

        return slots;
    }

    private sealed record NvidiaGpuInfo(string Name, long MemoryBytes);

    private static List<string> SplitLspciFields(string line)
    {
        var fields = new List<string>();
        var i = 0;

        // Skip leading slot identifier (e.g. "01:00.0")
        while (i < line.Length && line[i] != ' ') i++;
        fields.Add(i == 0 ? string.Empty : line[..i]);

        while (i < line.Length)
        {
            while (i < line.Length && line[i] == ' ') i++;
            if (i >= line.Length) break;
            if (line[i] == '"')
            {
                i++;
                var start = i;
                while (i < line.Length && line[i] != '"') i++;
                fields.Add(line[start..i]);
                if (i < line.Length) i++; // consume closing quote
            }
            else
            {
                var start = i;
                while (i < line.Length && line[i] != ' ') i++;
                fields.Add(line[start..i]);
            }
        }
        return fields;
    }

    public MemoryInfo GetMemoryInfo()
    {
        var content = _files.TryReadAllText("/proc/meminfo");
        if (string.IsNullOrEmpty(content))
        {
            return SystemInfoUtilities.GetGcMemoryInfoFallback();
        }
        return ParseProcMemInfo(content);
    }

    /// <summary>
    /// Parses <c>/proc/meminfo</c>'s <c>MemTotal</c> and <c>MemAvailable</c> rows
    /// (both reported in kB) into a <see cref="MemoryInfo"/> in bytes.
    /// </summary>
    internal static MemoryInfo ParseProcMemInfo(string content)
    {
        long totalKb = 0;
        long availKb = 0;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = colon + 1 < line.Length ? line[(colon + 1)..].Trim() : string.Empty;
            // Strip trailing "kB" if present.
            var spaceIdx = value.IndexOf(' ');
            if (spaceIdx > 0) value = value[..spaceIdx];

            if (key.Equals("MemTotal", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out totalKb);
            }
            else if (key.Equals("MemAvailable", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out availKb);
            }
        }

        return new MemoryInfo(totalKb * 1024L, availKb * 1024L);
    }

    public DiskInfo GetDiskInfo(string path) => SystemInfoUtilities.GetDiskInfo(path);

    public void OpenBrowser(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        _runner.Start("xdg-open", new[] { url }, useShellExecute: false);
    }

    public void OpenFileExplorer(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _runner.Start("xdg-open", new[] { path }, useShellExecute: false);
    }

    private sealed record ClipboardTool(string FileName, IReadOnlyList<string> Arguments);
}
