// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Diagnostics;
using Foundry.Core.Platform;

namespace Foundry.Cli.Tests.Commands.Diagnostics;

/// <summary>
/// Track 5 — diagnostics parity. The Adreno warning heuristic must be platform
/// agnostic, and JSON output for nullable GPU fields must be shape-stable.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DiagnosticsParityTests
{
    [Fact]
    public void IsAdrenoGpu_LinuxLspciStyleNameAndVendor_Fires()
    {
        // Linux lspci surfaces: name="Qualcomm Adreno X1-85", vendor="Qualcomm".
        var device = new GpuDeviceInfo("Qualcomm Adreno X1-85", "Qualcomm", null);
        Assert.True(DiagnosticsCollector.IsAdrenoGpu(device));
    }

    [Fact]
    public void IsAdrenoGpu_WindowsWmiStyleWithTrademarkParentheticals_Fires()
    {
        // Windows WMI surfaces: name="Qualcomm(R) Adreno(TM) X1-85 GPU",
        // vendor="Qualcomm Technologies, Inc.". The "(R)"/"(TM)" must be
        // stripped during normalization so the keywords match.
        var device = new GpuDeviceInfo(
            "Qualcomm(R) Adreno(TM) X1-85 GPU",
            "Qualcomm Technologies, Inc.",
            8L * 1024 * 1024 * 1024);
        Assert.True(DiagnosticsCollector.IsAdrenoGpu(device));
    }

    [Fact]
    public void IsAdrenoGpu_NameContainsBothKeywords_FiresEvenIfVendorIsUnrelated()
    {
        // The heuristic intentionally matches on the concatenation of Name and
        // Vendor — when the adapter NAME already contains both keywords, the
        // warning fires regardless of vendor reporting quirks. Accepted
        // false-positive trade-off: a non-Adreno adapter whose name literally
        // contains "Qualcomm" and "Adreno" is implausible enough that broad
        // matching is preferable to missing real Adreno hosts.
        var device = new GpuDeviceInfo(
            "Qualcomm(R) Adreno(TM) X1-85 GPU",
            "Advanced Micro Devices, Inc.",
            null);
        Assert.True(DiagnosticsCollector.IsAdrenoGpu(device));
    }

    [Fact]
    public void IsAdrenoGpu_NvidiaDiscreteGpu_DoesNotFire()
    {
        var device = new GpuDeviceInfo("NVIDIA GeForce RTX 4090", "NVIDIA", 24L * 1024 * 1024 * 1024);
        Assert.False(DiagnosticsCollector.IsAdrenoGpu(device));
    }

    [Fact]
    public void IsAdrenoGpu_AppleSiliconIntegratedGpu_DoesNotFire()
    {
        // macOS sysprofiler-style — no Adreno on macOS but heuristic must be safe.
        var device = new GpuDeviceInfo("Apple M3 Pro", "Apple", null);
        Assert.False(DiagnosticsCollector.IsAdrenoGpu(device));
    }

    [Fact]
    public void IsAdrenoGpu_VendorOnlyQualcommNoAdreno_DoesNotFire()
    {
        // Defensive: a Qualcomm-branded adapter that is NOT Adreno (hypothetical
        // future SoC) should not trip the Adreno-specific guidance.
        var device = new GpuDeviceInfo("Qualcomm Display Controller", "Qualcomm", null);
        Assert.False(DiagnosticsCollector.IsAdrenoGpu(device));
    }

    [Fact]
    public void FormatGpu_NullVideoMemory_RendersEmDashInTextOutput()
    {
        var report = ReportWithGpu(new GpuDiagnosticsItem
        {
            Name = "Apple M3 Pro",
            Vendor = "Apple",
            VideoMemoryBytes = null,
        });

        var rows = DiagnosticsFormatting.ToTableRows(report);
        var gpuRow = rows.Single(r => r.Section == "System" && r.Metric == "GPU");
        Assert.Contains("(—)", gpuRow.Value);
    }

    [Fact]
    public void FormatGpu_PopulatedVideoMemory_RendersHumanReadableSize()
    {
        var report = ReportWithGpu(new GpuDiagnosticsItem
        {
            Name = "NVIDIA GeForce RTX 4090",
            Vendor = "NVIDIA",
            VideoMemoryBytes = 24L * 1024 * 1024 * 1024,
        });

        var rows = DiagnosticsFormatting.ToTableRows(report);
        var gpuRow = rows.Single(r => r.Section == "System" && r.Metric == "GPU");
        Assert.Contains("(24.0 GB)", gpuRow.Value);
    }

    [Fact]
    public void JsonShape_GpuWithNullVendorAndMemory_IncludesBothPropertiesAsNull()
    {
        var report = ReportWithGpu(new GpuDiagnosticsItem
        {
            Name = "Apple M3 Pro",
            Vendor = null,
            VideoMemoryBytes = null,
        });

        var json = JsonSerializer.Serialize(report, DiagnosticsJsonContext.Default.DiagnosticsReport);
        using var doc = JsonDocument.Parse(json);
        var gpu = doc.RootElement.GetProperty("system").GetProperty("gpus")[0];

        Assert.True(gpu.TryGetProperty("vendor", out var vendor));
        Assert.Equal(JsonValueKind.Null, vendor.ValueKind);
        Assert.True(gpu.TryGetProperty("videoMemoryBytes", out var vram));
        Assert.Equal(JsonValueKind.Null, vram.ValueKind);
    }

    [Fact]
    public void JsonShape_GpuWithPopulatedVendorAndMemory_IncludesBothProperties()
    {
        var report = ReportWithGpu(new GpuDiagnosticsItem
        {
            Name = "NVIDIA GeForce RTX 4090",
            Vendor = "NVIDIA",
            VideoMemoryBytes = 24L * 1024 * 1024 * 1024,
        });

        var json = JsonSerializer.Serialize(report, DiagnosticsJsonContext.Default.DiagnosticsReport);
        using var doc = JsonDocument.Parse(json);
        var gpu = doc.RootElement.GetProperty("system").GetProperty("gpus")[0];

        Assert.Equal("NVIDIA", gpu.GetProperty("vendor").GetString());
        Assert.Equal(24L * 1024 * 1024 * 1024, gpu.GetProperty("videoMemoryBytes").GetInt64());
    }

    [Fact]
    public void ArchitectureRow_AppearsInBothTableAndMarkdown()
    {
        // Dogfood feedback: `status --clipboard` (markdown) used to include an
        // Architecture row that the on-screen table omitted, so users couldn't
        // see the value live and were surprised by the extra row in copies.
        var report = ReportWithGpu(new GpuDiagnosticsItem { Name = "Test GPU" });

        var rows = DiagnosticsFormatting.ToTableRows(report);
        var markdown = DiagnosticsFormatting.ToMarkdown(report);

        Assert.Contains(rows, r => r.Section == "System" && r.Metric == "Architecture" && r.Value == "X64");
        Assert.Contains("**Architecture:** X64", markdown);
    }

    private static DiagnosticsReport ReportWithGpu(GpuDiagnosticsItem gpu) => new()
    {
        System = new SystemDiagnosticsSection
        {
            OperatingSystem = "Test OS",
            Architecture = "X64",
            DotNet = ".NET 9.0",
            Cpu = "Test CPU",
            LogicalCores = 8,
            Gpus = new[] { gpu },
            TotalMemoryBytes = 0,
            AvailableMemoryBytes = 0,
            DiskPath = "/",
            DiskTotalBytes = 0,
            DiskFreeBytes = 0,
        },
        Service = new ServiceDiagnosticsSection { State = "ready", Ready = true },
        Models = new ModelDiagnosticsSection(),
        Connectivity = new ConnectivityDiagnosticsSection { LocalServiceReachable = true },
    };
}
