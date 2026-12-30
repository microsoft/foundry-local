// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Foundry.Core.Platform.Process;

/// <summary>
/// Production <see cref="IProcessRunner"/> backed by <see cref="System.Diagnostics.Process"/>.
/// </summary>
internal sealed partial class DefaultProcessRunner : IProcessRunner
{
    private const int ExecuteAccess = 1;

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
            FileName = ResolveExecutable(fileName, Environment.GetEnvironmentVariable("PATH")),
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

        // A descendant can keep either pipe open after the direct process exits.
        // Share one deadline across process exit and both concurrent reads.
        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        var timer = Stopwatch.StartNew();
        TimeSpan Remaining() => timeoutMs < 0
            ? TimeSpan.FromMilliseconds(timeoutMs)
            : TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs - timer.ElapsedMilliseconds));

        using var drain = new OutputDrain(stdout, stderr);
        var reads = drain.Completion;
        if (!process.WaitForExit(Remaining()))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            throw new TimeoutException(
                $"Process '{fileName}' did not exit within {timeoutMs}ms.");
        }

        string[] output;
        try
        {
            output = reads.WaitAsync(Remaining()).GetAwaiter().GetResult();
        }
        catch (TimeoutException ex) when (ex != reads.Exception?.InnerException)
        {
            // Only annotate WaitAsync's deadline, not a fault from the reads themselves.
            throw new TimeoutException(
                $"Process '{fileName}' did not finish draining output within {timeoutMs}ms.", ex);
        }

        return new ProcessRunResult(process.ExitCode, output[0], output[1]);
    }

    internal sealed class OutputDrain : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();

        internal OutputDrain(StreamReader stdout, StreamReader stderr)
        {
            // Cancel the underlying reads, not just the wait for their results.
            Completion = Task.WhenAll(
                stdout.ReadToEndAsync(_cancellation.Token),
                stderr.ReadToEndAsync(_cancellation.Token));
        }

        internal Task<string[]> Completion { get; }

        public void Dispose()
        {
            if (!Completion.IsCompleted)
            {
                _cancellation.Cancel();
            }

            // This cleanup allowance is separate from the output deadline. Under
            // thread-pool starvation cancellation can finish after Dispose returns.
            try
            {
                if (!Completion.Wait(TimeSpan.FromMilliseconds(250)))
                {
                    _ = Completion.ContinueWith(static task => _ = task.Exception,
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
            }
            catch (AggregateException)
            {
                // Observe cancellation or a read fault without masking the original exception.
            }

            _cancellation.Dispose();
        }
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
            FileName = useShellExecute ? fileName : ResolveExecutable(fileName, Environment.GetEnvironmentVariable("PATH")),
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

    internal static string ResolveExecutable(string fileName, string? searchPath)
    {
        if (Path.IsPathFullyQualified(fileName))
        {
            return fileName;
        }

        var systemPath = OperatingSystem.IsWindows()
            ? fileName switch
            {
                "powershell.exe" => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", fileName),
                "clip.exe" => Path.Combine(Environment.SystemDirectory, fileName),
                "explorer.exe" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), fileName),
                _ => null,
            }
            : OperatingSystem.IsMacOS()
                ? fileName switch
                {
                    "pbcopy" or "pbpaste" or "open" or "vm_stat" => Path.Combine("/usr/bin", fileName),
                    "sysctl" or "system_profiler" => Path.Combine("/usr/sbin", fileName),
                    _ => null,
                }
                : null;
        if (systemPath is not null)
        {
            return systemPath;
        }

        if (fileName.Length > 0 && fileName == Path.GetFileName(fileName) && searchPath is not null)
        {
            var cwd = Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var directory in searchPath.Split(Path.PathSeparator))
            {
                if (!Path.IsPathFullyQualified(directory) ||
                    string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), cwd, comparison))
                {
                    continue;
                }

                var candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate) && CanExecute(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException($"Helper executable '{fileName}' was not found.", fileName);
    }

    private static bool CanExecute(string path) =>
        OperatingSystem.IsWindows() ||
        (OperatingSystem.IsMacOS() ? MacAccess(path, ExecuteAccess) : UnixAccess(path, ExecuteAccess)) == 0;

    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnixAccess(string path, int mode);

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MacAccess(string path, int mode);
}
