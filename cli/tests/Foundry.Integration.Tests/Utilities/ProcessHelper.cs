// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;

namespace Foundry.Integration.Tests.Utilities;

/// <summary>
/// Result from running a CLI subprocess.
/// </summary>
public sealed record ProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Elapsed);

/// <summary>
/// Utility for running the compiled CLI binary as a subprocess in E2E tests.
/// </summary>
public static class ProcessHelper
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Locates the compiled foundry CLI binary.
    /// Searches up from the test assembly directory to find the solution root,
    /// then navigates to the build output.
    /// </summary>
    public static string FindCliBinary(string? configuration = null)
    {
        var testDir = AppContext.BaseDirectory;
        var dir = new DirectoryInfo(testDir);

        // Walk up to find the solution root (contains foundry-local-cli.sln)
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "foundry-local-cli.sln")))
        {
            dir = dir.Parent;
        }

        if (dir == null)
        {
            throw new InvalidOperationException(
                $"Could not find solution root from test directory: {testDir}");
        }

        var binaryName = OperatingSystem.IsWindows() ? "foundry.exe" : "foundry";

        // Search both the modern `artifacts/bin/Foundry.Cli/` and the legacy
        // `src/Foundry.Cli/bin/` output layouts; pick the most recently written
        // matching binary so a freshly built debug exe wins over a stale one.
        var searchRoots = new[]
        {
            Path.Combine(dir.FullName, "artifacts", "bin", "Foundry.Cli"),
            Path.Combine(dir.FullName, "src", "Foundry.Cli", "bin"),
        };

        FileInfo? best = null;
        foreach (var root in searchRoots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }
            foreach (var path in Directory.EnumerateFiles(root, binaryName, SearchOption.AllDirectories))
            {
                if (configuration != null &&
                    !path.Contains(Path.DirectorySeparatorChar + configuration + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase) &&
                    !path.Contains(Path.DirectorySeparatorChar + configuration.ToLowerInvariant() + "_",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var info = new FileInfo(path);
                if (best is null || info.LastWriteTimeUtc > best.LastWriteTimeUtc)
                {
                    best = info;
                }
            }
        }

        if (best is not null)
        {
            return best.FullName;
        }

        throw new FileNotFoundException(
            $"CLI binary '{binaryName}' not found under: {string.Join(", ", searchRoots)}. " +
            "Ensure the project is built before running E2E tests.");
    }

    /// <summary>
    /// Runs the CLI binary with the specified arguments and captures output.
    /// </summary>
    public static async Task<ProcessResult> RunAsync(
        string[] arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        Dictionary<string, string>? environmentVariables = null)
    {
        var binaryPath = FindCliBinary();
        return await RunProcessAsync(binaryPath, arguments, workingDirectory, timeout, environmentVariables);
    }

    /// <summary>
    /// Runs an arbitrary process and captures output.
    /// </summary>
    public static async Task<ProcessResult> RunProcessAsync(
        string fileName,
        string[] arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        Dictionary<string, string>? environmentVariables = null)
    {
        var effectiveTimeout = timeout ?? DefaultTimeout;

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (workingDirectory != null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        if (environmentVariables != null)
        {
            foreach (var (key, value) in environmentVariables)
            {
                startInfo.Environment[key] = value;
            }
        }

        var stopwatch = Stopwatch.StartNew();
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start process: {fileName}");

        using var cts = new CancellationTokenSource(effectiveTimeout);

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);

            await process.WaitForExitAsync(cts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            stopwatch.Stop();

            return new ProcessResult(process.ExitCode, stdout, stderr, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* process may have already exited */ }
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            stopwatch.Stop();
            throw new TimeoutException(
                $"Process '{fileName}' did not exit within {effectiveTimeout.TotalSeconds}s timeout.");
        }
    }
}
