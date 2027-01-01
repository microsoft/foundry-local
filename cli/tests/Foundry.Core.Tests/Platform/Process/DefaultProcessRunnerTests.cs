// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform.Process;

namespace Foundry.Core.Tests.Platform.Process;

public class DefaultProcessRunnerTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true)]
    [InlineData(false)]
    public void Run_DescendantKeepsOnePipeOpen_UsesRemainingTimeout(bool stdout)
    {
        // Each stage fits the budget alone, but the two together exceed it.
        // Only mark the writer as started once the direct process has exited.
        var directory = Directory.CreateTempSubdirectory("foundry-pipe-");
        var started = Path.Combine(directory.FullName, "started");
        var finished = Path.Combine(directory.FullName, "finished");
        try
        {
            var runner = new DefaultProcessRunner();
            string executable;
            string[] arguments;
            if (OperatingSystem.IsWindows())
            {
                executable = "powershell.exe";
                var script = $"""
                    $child = New-Object System.Diagnostics.ProcessStartInfo
                    $child.FileName = Join-Path $PSHOME 'powershell.exe'
                    $child.EnvironmentVariables['PIPE_DIR'] = '{directory.FullName.Replace("'", "''")}'
                    $child.Arguments = "-NoProfile -NonInteractive -Command " +
                        "Wait-Process -Id $PID -Timeout 10 -ErrorAction SilentlyContinue; " +
                        'New-Item $env:PIPE_DIR\started -ItemType Directory | Out-Null; ' +
                        'Start-Sleep 3; New-Item $env:PIPE_DIR\finished -ItemType Directory | Out-Null'
                    $child.UseShellExecute = $false
                    $child.RedirectStandard{(stdout ? "Error" : "Output")} = $true
                    [System.Diagnostics.Process]::Start($child).Dispose()
                    Start-Sleep 3
                    """;
                arguments = ["-NoProfile", "-NonInteractive", "-Command", script];
            }
            else
            {
                executable = "/bin/sh";
                // In a subshell $$ still identifies the direct shell.
                var script = $"""
                    cd "$1" || exit 1
                    sleep 3
                    (
                        for i in 1 2 3 4 5 6 7 8 9 10; do
                            kill -0 $$ 2>/dev/null || break
                            sleep 0.1
                        done
                        kill -0 $$ 2>/dev/null && exit 1
                        mkdir started
                        sleep 3
                        mkdir finished
                    ) {(stdout ? "2" : "1")}>/dev/null &
                    """;
                arguments = ["-c", script, "foundry-pipe", directory.FullName];
            }

            const int timeoutMs = 4500;
            var error = Record.Exception(() => runner.Run(executable, arguments, timeoutMs: timeoutMs));
            var startedAtReturn = Directory.Exists(started);
            var finishedAtReturn = Directory.Exists(finished);

            // Let the bounded writer finish before removing its directory.
            var completed = SpinWait.SpinUntil(() => Directory.Exists(finished), TimeSpan.FromSeconds(15));
            var timeout = Assert.IsType<TimeoutException>(error);
            Assert.True(startedAtReturn, "The writer must have observed the direct process exit.");
            Assert.False(finishedAtReturn, "Run waited for the inherited pipe to close.");
            Assert.True(completed, "The writer did not finish.");
            Assert.Contains(executable, timeout.Message, StringComparison.Ordinal);
            Assert.Contains("draining output", timeout.Message, StringComparison.Ordinal);
            Assert.Contains($"{timeoutMs}ms", timeout.Message, StringComparison.Ordinal);
            Assert.IsType<TimeoutException>(timeout.InnerException);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task OutputDrain_Dispose_CompletesReadsBeforeWriterIsReleased()
    {
        var directory = Directory.CreateTempSubdirectory("foundry-held-");
        var start = new System.Diagnostics.ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.Environment["PIPE_DIR"] = directory.FullName;
        // Both pipes stay open until the test signals release. The watchdog
        // bounds a failing test and deliberately does not acknowledge release.
        if (OperatingSystem.IsWindows())
        {
            start.FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("""
                $child = New-Object System.Diagnostics.ProcessStartInfo
                $child.FileName = Join-Path $PSHOME 'powershell.exe'
                $child.UseShellExecute = $false
                $child.RedirectStandardInput = $true
                $child.Arguments = '-NoProfile -NonInteractive -Command ' +
                    'New-Item $env:PIPE_DIR\ready -ItemType Directory | Out-Null; ' +
                    'for ($i=0; $i -lt 150; $i++) { ' +
                    'if (!$sent -and (Test-Path $env:PIPE_DIR\probe)) { ' +
                    '[Console]::Out.Write([char]88); [Console]::Error.Write([char]89); ' +
                    'New-Item $env:PIPE_DIR\sent -ItemType Directory | Out-Null; $sent=$true }; ' +
                    'if (Test-Path $env:PIPE_DIR\release) { New-Item $env:PIPE_DIR\released -ItemType Directory | Out-Null; exit }; ' +
                    'Start-Sleep -Milliseconds 100 }'
                [System.Diagnostics.Process]::Start($child).Dispose()
                """);
        }
        else
        {
            start.FileName = "/bin/sh";
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("""
                (
                    cd "$PIPE_DIR" || exit 1
                    mkdir ready
                    i=0
                    while [ "$i" -lt 150 ]; do
                        if [ -d probe ] && [ ! -d sent ]; then
                            printf X
                            printf Y >&2
                            mkdir sent
                        fi
                        if [ -d release ]; then mkdir released; exit; fi
                        sleep 0.1
                        i=$((i+1))
                    done
                ) &
                """);
        }

        bool Exists(string name) => Directory.Exists(Path.Combine(directory.FullName, name));
        try
        {
            using var process = System.Diagnostics.Process.Start(start)!;
            using var stdout = process.StandardOutput;
            using var stderr = process.StandardError;
            var drain = new DefaultProcessRunner.OutputDrain(stdout, stderr);
            var ready = process.WaitForExit(10_000) &&
                SpinWait.SpinUntil(() => Exists("ready"), TimeSpan.FromSeconds(5));
            var pending = !drain.Completion.IsCompleted;
            var cleanup = Task.Run(drain.Dispose);
            Task markers = Task.CompletedTask;
            try
            {
                Assert.True(ready && pending, "The descendant must be holding the pipes after its parent exits.");
                await cleanup.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(drain.Completion.IsCanceled, "Both reads must end before the writer is released.");

                // A canceled WaitAsync wrapper can hide a read still consuming the pipe.
                // Send fresh bytes before starting replacement reads on the original streams.
                Directory.CreateDirectory(Path.Combine(directory.FullName, "probe"));
                Assert.True(SpinWait.SpinUntil(() => Exists("sent"), TimeSpan.FromSeconds(5)));
                var output = new byte[1];
                var error = new byte[1];
                var readOut = stdout.BaseStream.ReadAsync(output.AsMemory()).AsTask();
                var readErr = stderr.BaseStream.ReadAsync(error.AsMemory()).AsTask();
                markers = Task.WhenAll(readOut, readErr);
                await Task.WhenAny(markers, Task.Delay(TimeSpan.FromSeconds(2)));
                Assert.True(markers.IsCompletedSuccessfully,
                    $"Missing post-cancellation markers. stdout={readOut.Status}, stderr={readErr.Status}");
                Assert.Equal((byte)'X', output[0]);
                Assert.Equal((byte)'Y', error[0]);
            }
            finally
            {
                Directory.CreateDirectory(Path.Combine(directory.FullName, "release"));
                Assert.True(SpinWait.SpinUntil(() => Exists("released"), TimeSpan.FromSeconds(5)),
                    "The writer must acknowledge the explicit release, not expire on its watchdog.");
                await Task.WhenAll(cleanup, markers).WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Run_DescendantWritesWithinRemainingTimeout_CapturesBothStreams()
    {
        var runner = new DefaultProcessRunner();
        const int timeoutMs = 4500;
        var result = OperatingSystem.IsWindows()
            ? runner.Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", """
                $child = New-Object System.Diagnostics.ProcessStartInfo
                $child.FileName = Join-Path $PSHOME 'powershell.exe'
                $child.UseShellExecute = $false
                $child.RedirectStandardInput = $true
                $child.Arguments = "-NoProfile -NonInteractive -Command " +
                    "Wait-Process -Id $PID -Timeout 3 -ErrorAction SilentlyContinue; " +
                    "Start-Sleep 1; [Console]::Out.Write('late'); [Console]::Error.Write('error')"
                [System.Diagnostics.Process]::Start($child).Dispose()
                exit 17
                """], timeoutMs: timeoutMs)
            : runner.Run("/bin/sh", ["-c", """
                (
                    for i in 1 2 3 4 5 6 7 8 9 10; do
                        kill -0 $$ 2>/dev/null || break
                        sleep 0.1
                    done
                    sleep 1
                    printf late
                    printf error >&2
                ) &
                exit 17
                """], timeoutMs: timeoutMs);

        Assert.Equal(new ProcessRunResult(17, "late", "error"), result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Run_NormalExit_CapturesBothStreamsAndExitCode()
    {
        var runner = new DefaultProcessRunner();
        var result = OperatingSystem.IsWindows()
            ? runner.Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command",
                "[Console]::Out.Write('out'); [Console]::Error.Write('err'); exit 17"])
            : runner.Run("/bin/sh", ["-c", "printf out; printf err >&2; exit 17"]);

        Assert.Equal(new ProcessRunResult(17, "out", "err"), result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Start_BogusExecutable_ThrowsFileNotFound()
    {
        var runner = new DefaultProcessRunner();

        Assert.Throws<FileNotFoundException>(() =>
            runner.Start(
                "this-executable-definitely-does-not-exist-foundry-test",
                Array.Empty<string>(),
                useShellExecute: false));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ResolveExecutable_IgnoresRelativePathsAndTheWorkingDirectory()
    {
        var executable = Environment.ProcessPath!;
        var file = Path.GetFileName(executable);
        var directory = Path.GetDirectoryName(executable)!;
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, directory);
        var unsafePath = string.Join(Path.PathSeparator, "", ".", Environment.CurrentDirectory,
            Path.IsPathFullyQualified(relative) ? "" : relative);

        Assert.Throws<FileNotFoundException>(() => DefaultProcessRunner.ResolveExecutable(file, unsafePath));
        if (relative != ".")
        {
            Assert.Equal(executable,
                DefaultProcessRunner.ResolveExecutable(file, unsafePath + Path.PathSeparator + directory));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ResolveExecutable_SkipsUnixFileWithoutExecutePermission()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("foundry-executable-");
        try
        {
            var file = Path.GetFileName(Environment.ProcessPath)!;
            var nonExecutable = Path.Combine(directory.FullName, file);
            File.WriteAllText(nonExecutable, "");
            File.SetUnixFileMode(nonExecutable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var searchPath = directory.FullName + Path.PathSeparator + Path.GetDirectoryName(Environment.ProcessPath);

            Assert.Equal(Environment.ProcessPath, DefaultProcessRunner.ResolveExecutable(file, searchPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
