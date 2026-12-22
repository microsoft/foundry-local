// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;

namespace Foundry.Core.Platform.Process;

/// <summary>
/// Production <see cref="IProcessRunner"/> backed by <see cref="System.Diagnostics.Process"/>.
/// </summary>
internal sealed class DefaultProcessRunner : IProcessRunner
{
    public ProcessRunResult Run(
        string fileName,
        IReadOnlyList<string> arguments,
        string? stdin = null,
        int timeoutMs = 10_000)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException(
                $"Failed to start process '{fileName}'.");

        if (stdin is not null)
        {
            process.StandardInput.Write(stdin);
            process.StandardInput.Close();
        }

        // Read both streams concurrently to avoid deadlocking on the OS pipe buffer.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException(
                $"Process '{fileName}' did not exit within {timeoutMs}ms.");
        }

        // After WaitForExit returns true, ensure async stream reads complete too.
        process.WaitForExit();

        return new ProcessRunResult(
            process.ExitCode,
            stdoutTask.GetAwaiter().GetResult(),
            stderrTask.GetAwaiter().GetResult());
    }

    public ProcessRunResult? TryRun(
        string fileName,
        IReadOnlyList<string> arguments,
        string? stdin = null,
        int timeoutMs = 10_000)
    {
        try
        {
            return Run(fileName, arguments, stdin, timeoutMs);
        }
        catch (Win32Exception)
        {
            // ENOENT / "The system cannot find the file specified" — caller is
            // probing for an optional helper.
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public void Start(
        string fileName,
        IReadOnlyList<string> arguments,
        bool useShellExecute = false)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = useShellExecute,
            CreateNoWindow = !useShellExecute,
        };
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var _ = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException(
                $"Failed to start process '{fileName}'.");
    }
}
