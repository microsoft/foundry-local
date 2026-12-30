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
