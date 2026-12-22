// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Foundry.Core.Platform.Process;

namespace Foundry.Core.Platform;

/// <summary>
/// Windows <see cref="IPlatformService"/>. Shells out via PowerShell <c>Get-CimInstance</c>
/// for CPU/GPU info, <c>clip.exe</c> for clipboard, and <c>explorer.exe</c> for both
/// browser and file-explorer side effects.
/// </summary>
public sealed partial class WindowsPlatformService : IPlatformService
{
    private readonly IProcessRunner _runner;

    /// <summary>Creates a service backed by the production <see cref="IProcessRunner"/>.</summary>
    public WindowsPlatformService()
        : this(new DefaultProcessRunner())
    {
    }

    internal WindowsPlatformService(IProcessRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
    }

    public string PlatformName => "Windows";

    public string? ReadClipboardText() => WindowsClipboard.TryReadText();

    public void CopyToClipboard(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        // clip.exe reads from stdin and copies to the clipboard. Empty input clears it.
        // TryRun translates "tool missing" (Win32Exception / FileNotFoundException) into
        // null so we can surface the contract-defined PlatformNotSupportedException.
        var result = _runner.TryRun("clip.exe", Array.Empty<string>(), stdin: text);
        if (result is null)
        {
            throw new PlatformNotSupportedException(
                "clip.exe is not available on this system; clipboard support is unavailable.");
        }
        if (result.ExitCode != 0)
        {
            throw new PlatformNotSupportedException(
                $"clip.exe exited with code {result.ExitCode}. {Trim(result.StandardError)}".TrimEnd());
        }
    }

    private static readonly string[] CpuInfoPowerShellArgs =
    {
        "-NoProfile",
        "-NonInteractive",
        "-Command",
        "Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors | ConvertTo-Csv -NoTypeInformation",
    };

    private static readonly string[] GpuInfoPowerShellArgs =
    {
        "-NoProfile",
        "-NonInteractive",
        "-Command",
        "Get-CimInstance Win32_VideoController | Select-Object Name,AdapterRAM,AdapterCompatibility | ConvertTo-Csv -NoTypeInformation",
    };

    // NPU detection: enumerate Win32_PnPEntity and filter to known NPU
    // device names. Recognised patterns (case-insensitive):
    //   Hexagon                — Qualcomm Snapdragon X (Windows on ARM)
    //   AI Boost               — Intel Core Ultra
    //   XDNA / Ryzen AI        — AMD Ryzen AI
    //   NPU Compute Accelerator — Windows 11 24H2+ generic name
    // The -match filter keeps the CSV small (typically 0–2 rows) so the
    // CLI doesn't pay for parsing the full PnP enumeration.
    private static readonly string[] NpuInfoPowerShellArgs =
    {
        "-NoProfile",
        "-NonInteractive",
        "-Command",
        "Get-CimInstance Win32_PnPEntity | Where-Object { $_.Name -match 'Hexagon|AI Boost|XDNA|Ryzen AI|Neural Processor|NPU Compute Accelerator' } | " +
        "Select-Object Name,Manufacturer | ConvertTo-Csv -NoTypeInformation",
    };

    private static string Trim(string s) => string.IsNullOrWhiteSpace(s) ? string.Empty : s.Trim();

    public CpuInfo GetCpuInfo()
    {
        var arch = RuntimeInformation.ProcessArchitecture.ToString();
        var result = _runner.TryRun("powershell.exe", CpuInfoPowerShellArgs);

        if (result is null || result.ExitCode != 0)
        {
            return new CpuInfo("Unknown", Environment.ProcessorCount, 0, arch);
        }

        return ParseWmiCpuCsv(result.StandardOutput, arch);
    }

    internal static CpuInfo ParseWmiCpuCsv(string csv, string architecture)
    {
        var rows = CsvParser.Parse(csv);
        if (rows.Count < 2)
        {
            return new CpuInfo("Unknown", Environment.ProcessorCount, 0, architecture);
        }

        var header = rows[0];
        var nameIdx = IndexOf(header, "Name");
        var coresIdx = IndexOf(header, "NumberOfCores");
        var logicalIdx = IndexOf(header, "NumberOfLogicalProcessors");

        var names = new List<string>();
        var physical = 0;
        var logical = 0;
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (nameIdx >= 0 && nameIdx < row.Count) names.Add(row[nameIdx].Trim());
            if (coresIdx >= 0 && coresIdx < row.Count && int.TryParse(row[coresIdx], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c)) physical += c;
            if (logicalIdx >= 0 && logicalIdx < row.Count && int.TryParse(row[logicalIdx], NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) logical += l;
        }

        if (logical == 0) logical = Environment.ProcessorCount;
        var combinedName = names.Count == 0 ? "Unknown" : string.Join(" + ", names);
        return new CpuInfo(combinedName, logical, physical, architecture);
    }

    public GpuInfo GetGpuInfo()
    {
        IReadOnlyList<GpuDeviceInfo> dxgiDevices;
        try
        {
            dxgiDevices = GetDxgiGpuInfo();
        }
        catch (COMException)
        {
            dxgiDevices = Array.Empty<GpuDeviceInfo>();
        }
        catch (DllNotFoundException)
        {
            dxgiDevices = Array.Empty<GpuDeviceInfo>();
        }
        catch (EntryPointNotFoundException)
        {
            dxgiDevices = Array.Empty<GpuDeviceInfo>();
        }

        if (dxgiDevices.Count > 0)
        {
            return new GpuInfo(dxgiDevices);
        }

        var result = _runner.TryRun("powershell.exe", GpuInfoPowerShellArgs);

        if (result is null || result.ExitCode != 0)
        {
            return new GpuInfo(Array.Empty<GpuDeviceInfo>());
        }

        return new GpuInfo(ParseWmiGpuCsv(result.StandardOutput));
    }

    private static unsafe IReadOnlyList<GpuDeviceInfo> GetDxgiGpuInfo()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<GpuDeviceInfo>();
        }

        var factoryId = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        var hResult = CreateDXGIFactory1(ref factoryId, out var factory);
        if (hResult < 0)
        {
            return Array.Empty<GpuDeviceInfo>();
        }

        try
        {
            var devices = new List<GpuDeviceInfo>();
            for (uint index = 0; ; index++)
            {
                var factoryVtable = *(nint**)factory;
                var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)factoryVtable[DxgiFactoryEnumAdapters1Slot];
                var adapterResult = enumAdapters1(factory, index, out var adapter);
                if (adapterResult == DxgiErrorNotFound)
                {
                    break;
                }
                if (adapterResult < 0)
                {
                    return Array.Empty<GpuDeviceInfo>();
                }

                try
                {
                    var adapterVtable = *(nint**)adapter;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<nint, out DXGI_ADAPTER_DESC1, int>)adapterVtable[DxgiAdapterGetDesc1Slot];
                    if (getDesc1(adapter, out var description) >= 0
                        && (description.Flags & DxgiAdapterFlagSoftware) == 0)
                    {
                        devices.Add(new GpuDeviceInfo(
                            GetDescription(description),
                            VendorName(description.VendorId),
                            checked((long)description.DedicatedVideoMemory.ToUInt64())));
                    }
                }
                finally
                {
                    ReleaseComObject(adapter);
                }
            }

            return devices;
        }
        finally
        {
            ReleaseComObject(factory);
        }
    }

    private static unsafe void ReleaseComObject(nint comObject)
    {
        var vtable = *(nint**)comObject;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
        release(comObject);
    }

    private static string? VendorName(uint vendorId) => vendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        _ => null,
    };

    private static unsafe string GetDescription(DXGI_ADAPTER_DESC1 description)
    {
        var descriptionPointer = description.Description;
        return Marshal.PtrToStringUni((nint)descriptionPointer, 128)?.TrimEnd('\0') ?? string.Empty;
    }

    public NpuInfo GetNpuInfo()
    {
        // The filter list and full args array are hoisted to NpuInfoPowerShellArgs
        // (see field declaration above for the recognised device-name patterns).
        var result = _runner.TryRun("powershell.exe", NpuInfoPowerShellArgs);

        if (result is null || result.ExitCode != 0)
        {
            return new NpuInfo(Array.Empty<NpuDeviceInfo>());
        }

        return new NpuInfo(ParseWmiNpuCsv(result.StandardOutput));
    }

    internal static IReadOnlyList<NpuDeviceInfo> ParseWmiNpuCsv(string csv)
    {
        var rows = CsvParser.Parse(csv);
        if (rows.Count < 2)
        {
            return Array.Empty<NpuDeviceInfo>();
        }

        var header = rows[0];
        var nameIdx = IndexOf(header, "Name");
        var vendorIdx = IndexOf(header, "Manufacturer");

        // Defensive: re-apply the name filter in code so a malformed WMI filter
        // (e.g. localized device names that match but aren't an NPU, or a future
        // PnP device that incidentally contains "NPU" in an unrelated context)
        // still gets caught. Also deduplicate — a single physical NPU sometimes
        // surfaces as multiple PnP entries (e.g. driver + compute partition).
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var devices = new List<NpuDeviceInfo>(rows.Count - 1);
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            var name = nameIdx >= 0 && nameIdx < row.Count ? row[nameIdx].Trim() : string.Empty;
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }
            if (!IsNpuName(name))
            {
                continue;
            }
            if (!seen.Add(name))
            {
                continue;
            }

            string? vendor = vendorIdx >= 0 && vendorIdx < row.Count
                ? NullIfEmpty(row[vendorIdx].Trim())
                : null;

            devices.Add(new NpuDeviceInfo(name, vendor));
        }

        return devices;
    }

    private static bool IsNpuName(string name) =>
        name.Contains("Hexagon", StringComparison.OrdinalIgnoreCase)
        || name.Contains("AI Boost", StringComparison.OrdinalIgnoreCase)
        || name.Contains("XDNA", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Ryzen AI", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Neural Processor", StringComparison.OrdinalIgnoreCase)
        || name.Contains("NPU Compute Accelerator", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<GpuDeviceInfo> ParseWmiGpuCsv(string csv)
    {
        var rows = CsvParser.Parse(csv);
        if (rows.Count < 2)
        {
            return Array.Empty<GpuDeviceInfo>();
        }

        var header = rows[0];
        var nameIdx = IndexOf(header, "Name");
        var ramIdx = IndexOf(header, "DedicatedVideoMemory");
        if (ramIdx < 0)
        {
            ramIdx = IndexOf(header, "AdapterRAM");
        }
        var vendorIdx = IndexOf(header, "AdapterCompatibility");

        var devices = new List<GpuDeviceInfo>(rows.Count - 1);
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            var name = nameIdx >= 0 && nameIdx < row.Count ? row[nameIdx].Trim() : string.Empty;
            if (string.IsNullOrEmpty(name)) continue;

            string? vendor = vendorIdx >= 0 && vendorIdx < row.Count
                ? NullIfEmpty(row[vendorIdx].Trim())
                : null;

            long? ram = null;
            if (ramIdx >= 0 && ramIdx < row.Count
                && long.TryParse(row[ramIdx], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r)
                && r > 0)
            {
                ram = r;
            }

            devices.Add(new GpuDeviceInfo(name, vendor, ram));
        }

        return devices;
    }

    public MemoryInfo GetMemoryInfo()
    {
        try
        {
            var status = new MEMORYSTATUSEX
            {
                dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>(),
            };
            if (GlobalMemoryStatusEx(ref status))
            {
                return new MemoryInfo((long)status.ullTotalPhys, (long)status.ullAvailPhys);
            }
        }
        catch
        {
            // Fall through to GC-based fallback so callers always get *some* value.
        }
        return SystemInfoUtilities.GetGcMemoryInfoFallback();
    }

    public DiskInfo GetDiskInfo(string path) => SystemInfoUtilities.GetDiskInfo(path);

    [SupportedOSPlatform("windows")]
    public void OpenBrowser(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        _runner.Start(url, Array.Empty<string>(), useShellExecute: true);
    }

    [SupportedOSPlatform("windows")]
    public void OpenFileExplorer(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _runner.Start("explorer.exe", new[] { path }, useShellExecute: false);
    }

    private static int IndexOf(IReadOnlyList<string> header, string column)
    {
        for (var i = 0; i < header.Count; i++)
        {
            if (string.Equals(header[i], column, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint DxgiAdapterFlagSoftware = 2;
    // IUnknown (3) + IDXGIObject (4) + IDXGIFactory (5) = 12 inherited slots.
    private const int DxgiFactoryEnumAdapters1Slot = 12;
    // IUnknown (3) + IDXGIObject (4) + IDXGIAdapter (3) = 10 inherited slots.
    private const int DxgiAdapterGetDesc1Slot = 10;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DXGI_ADAPTER_DESC1
    {
        public fixed byte Description[256];
        public uint VendorId;
        public uint DeviceId;
        public uint SubsystemId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(ref Guid riid, out nint factory);
}
