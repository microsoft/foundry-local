// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using Foundry.Core.Output;

namespace Foundry.Cli.Commands.Diagnostics;

internal static class DiagnosticsFormatting
{
    public static IReadOnlyList<TableColumn<DiagnosticsTableRow>> TableColumns { get; } = new[]
    {
        new TableColumn<DiagnosticsTableRow>("Section", row => row.Section),
        new TableColumn<DiagnosticsTableRow>("Metric", row => row.Metric),
        new TableColumn<DiagnosticsTableRow>("Value", row => row.Value),
    };

    public static IReadOnlyList<DiagnosticsTableRow> ToTableRows(DiagnosticsReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var rows = new List<DiagnosticsTableRow>();
        AddRows(rows, "System", SystemRows(report));
        // (Architecture used to be markdown-only; emit it in both surfaces so
        // copy/paste from `status` and `status --clipboard` stay in sync.)
        AddRows(rows, "Service", ServiceRows(report));
        AddRows(rows, "Models", ModelRows(report));
        AddRows(rows, "Connectivity", ConnectivityRows(report));
        AddRows(rows, "Warnings", report.Warnings.Count == 0
            ? new[] { ("Status", "No warnings.") }
            : report.Warnings.Select((w, i) => ($"Warning {i + 1}", w)));
        return rows;
    }

    public static string ToMarkdown(DiagnosticsReport report) => ToMarkdown(report, forPublicIssue: false);

    private static string ToMarkdown(DiagnosticsReport report, bool forPublicIssue)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        AppendSection(sb, "System", SystemRows(report, forPublicIssue));
        AppendSection(sb, "Service", ServiceRows(report, forPublicIssue));
        AppendSection(sb, "Models", ModelRows(report));
        AppendSection(sb, "Connectivity", ConnectivityRows(report));
        if (forPublicIssue)
        {
            return sb.ToString();
        }

        sb.AppendLine("## Warnings");
        if (report.Warnings.Count == 0)
        {
            sb.AppendLine("- No warnings.");
        }
        else
        {
            foreach (var warning in report.Warnings)
            {
                sb.Append("- ").AppendLine(warning);
            }
        }
        return sb.ToString();
    }

    public static string ToIssueBody(DiagnosticsReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Problem");
        sb.AppendLine("<!-- Describe what happened and what you expected. -->");
        sb.AppendLine();
        sb.AppendLine("## Diagnostics");
        sb.AppendLine();
        sb.Append(ToMarkdown(report, forPublicIssue: true));
        return sb.ToString();
    }

    private static IEnumerable<(string Key, string Value)> SystemRows(DiagnosticsReport report, bool forPublicIssue = false)
    {
        yield return ("OS", report.System.OperatingSystem);
        yield return ("Architecture", report.System.Architecture);
        yield return ("CPU", $"{report.System.Cpu} ({report.System.LogicalCores} logical cores)");
        yield return ("GPU", report.System.Gpus.Count == 0 ? "Not detected" : string.Join(", ", report.System.Gpus.Select(FormatGpu)));
        // Only emit the NPU row when at least one device was detected — Macs
        // older than M1, most Linux hosts, and pre-AI-PC Windows machines have
        // no NPU at all and the row would otherwise read "Not detected" on the
        // overwhelming majority of installs.
        if (report.System.Npus.Count > 0)
        {
            yield return ("NPU", string.Join(", ", report.System.Npus.Select(FormatNpu)));
        }
        if (report.System.GpuUtilizationPercent is { } utilization)
        {
            yield return ("GPU/NPU utilization", FormatPercent(utilization));
        }
        yield return ("RAM", $"{FormatBytes(report.System.AvailableMemoryBytes)} available / {FormatBytes(report.System.TotalMemoryBytes)} total");
        var diskSize = $"{FormatBytes(report.System.DiskFreeBytes)} free / {FormatBytes(report.System.DiskTotalBytes)} total";
        yield return ("Disk", forPublicIssue ? diskSize : $"{diskSize} ({report.System.DiskPath})");
        yield return (".NET", report.System.DotNet);
    }

    private static IEnumerable<(string Key, string Value)> ServiceRows(DiagnosticsReport report, bool forPublicIssue = false)
    {
        yield return ("State", Server.ServerCommandTree.StateLabel(report.Service.State));
        // Web URLs are only meaningful once the daemon is running and advertising
        // endpoints. Suppress the row entirely when no URLs are available rather
        // than rendering an empty placeholder.
        if (!forPublicIssue && report.Service.WebUrls.Count > 0)
        {
            yield return ("Web URLs", string.Join(", ", report.Service.WebUrls));
        }
        if (!string.IsNullOrWhiteSpace(report.Service.CliVersion))
        {
            yield return ("CLI version", report.Service.CliVersion!);
        }
        if (!string.IsNullOrWhiteSpace(report.Service.DaemonVersion))
        {
            yield return ("Daemon version", report.Service.DaemonVersion!);
        }
        if (report.Service.ProtocolVersion is { } protocolVersion)
        {
            yield return ("IPC protocol", protocolVersion.ToString(CultureInfo.InvariantCulture));
        }
        if (!string.IsNullOrWhiteSpace(report.Service.SdkPackageVersion))
        {
            yield return ("Foundry Local SDK package", report.Service.SdkPackageVersion!);
        }
        if (!string.IsNullOrWhiteSpace(report.Service.RuntimePackageVersion))
        {
            yield return ("Foundry Local Runtime package", report.Service.RuntimePackageVersion!);
        }
        if (!string.IsNullOrWhiteSpace(report.Service.OrtPackageVersion))
        {
            yield return ("ONNX Runtime package", report.Service.OrtPackageVersion!);
        }
        if (!string.IsNullOrWhiteSpace(report.Service.OrtGenAiPackageVersion))
        {
            yield return ("ONNX Runtime GenAI package", report.Service.OrtGenAiPackageVersion!);
        }
        if (!string.IsNullOrWhiteSpace(report.Service.NativeRuntimeVersion))
        {
            yield return ("Foundry Local native runtime", report.Service.NativeRuntimeVersion!);
        }
        if (!string.IsNullOrWhiteSpace(report.Service.NativeOrtVersion))
        {
            yield return ("ONNX Runtime native", report.Service.NativeOrtVersion!);
        }
        if (!forPublicIssue && !string.IsNullOrWhiteSpace(report.Service.Diagnostic))
        {
            yield return ("Failure diagnostic", report.Service.Diagnostic!);
        }
    }

    private static IEnumerable<(string Key, string Value)> ModelRows(DiagnosticsReport report)
    {
        // When the daemon is not running the counts are unknown; skip the rows
        // so the table doesn't fill up with "unknown" placeholders. If all three
        // are unknown the Models section disappears entirely.
        if (report.Models.Available is { } available)
        {
            yield return ("Available variants", FormatCount(available));
        }
        if (report.Models.Loaded is { } loaded)
        {
            yield return ("Loaded", FormatCount(loaded));
        }
        if (report.Models.Cached is { } cached)
        {
            yield return ("Cached", FormatCount(cached));
        }
    }

    private static IEnumerable<(string Key, string Value)> ConnectivityRows(DiagnosticsReport report)
    {
        yield return ("Local service", report.Connectivity.LocalServiceReachable ? "Reachable" : "Not reachable");
        // Only emit model registry reachability when we actually probed it
        // (i.e. the daemon was running and we attempted a catalog query).
        switch (report.Connectivity.ModelRegistryReachable)
        {
            case true:
                yield return ("Model registry", "Reachable");
                break;
            case false:
                yield return ("Model registry", "Not reachable");
                break;
        }
    }

    private static void AddRows(
        List<DiagnosticsTableRow> rows,
        string section,
        IEnumerable<(string Key, string Value)> metrics)
    {
        foreach (var (key, value) in metrics)
        {
            rows.Add(new DiagnosticsTableRow
            {
                Section = section,
                Metric = key,
                Value = value,
            });
        }
    }

    private static void AppendSection(StringBuilder sb, string title, IEnumerable<(string Key, string Value)> rows)
    {
        var materialized = rows as IReadOnlyCollection<(string Key, string Value)> ?? rows.ToList();
        if (materialized.Count == 0)
        {
            return;
        }
        sb.Append("## ").AppendLine(title);
        foreach (var (key, value) in materialized)
        {
            sb.Append("- **").Append(key).Append(":** ").AppendLine(value);
        }
        sb.AppendLine();
    }

    private static string FormatGpu(GpuDiagnosticsItem gpu)
    {
        var vendor = string.IsNullOrWhiteSpace(gpu.Vendor) ? null : gpu.Vendor;
        // Render VRAM consistently across platforms — Windows populates AdapterRAM,
        // while macOS/Linux typically don't. Use an em-dash so the field shape is
        // identical regardless of host.
        var memory = gpu.VideoMemoryBytes is null ? "—" : FormatBytes(gpu.VideoMemoryBytes.Value);
        return string.Join(" ", new[] { vendor, gpu.Name, $"({memory})" }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private static string FormatNpu(NpuDiagnosticsItem npu)
    {
        // NPU records carry only Name + Vendor — there is no portable equivalent
        // of VRAM to report (NPUs typically share system memory).
        var vendor = string.IsNullOrWhiteSpace(npu.Vendor) ? null : npu.Vendor;
        // Avoid emitting the vendor twice when the device name already starts
        // with it (e.g. WMI returns "Qualcomm(R) Hexagon(TM) NPU" with vendor
        // "Qualcomm Technologies, Inc.").
        if (vendor is not null && npu.Name.StartsWith(vendor, StringComparison.OrdinalIgnoreCase))
        {
            vendor = null;
        }
        return string.Join(" ", new[] { vendor, npu.Name }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private static string FormatCount(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string FormatPercent(double value) => value.ToString("0.#", CultureInfo.InvariantCulture) + "%";

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? value.ToString("0", CultureInfo.InvariantCulture) + " " + units[unit]
            : value.ToString("0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}
