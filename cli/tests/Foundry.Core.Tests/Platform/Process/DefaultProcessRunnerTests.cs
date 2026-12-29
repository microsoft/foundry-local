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
        // The direct process and the inherited writer each run for less than
        // the timeout, but together exceed it. Both finish even on a broken runner.
        var runner = new DefaultProcessRunner();
        if (OperatingSystem.IsWindows())
        {
            // Redirect one stream so the other inherits the runner's pipe.
            var script = $"""
                $child = New-Object System.Diagnostics.ProcessStartInfo
                $child.FileName = Join-Path $PSHOME 'powershell.exe'
                $child.Arguments = '-NoProfile -NonInteractive -Command Start-Sleep 2'
                $child.UseShellExecute = $false
                $child.RedirectStandard{(stdout ? "Error" : "Output")} = $true
                Start-Sleep 2
                [System.Diagnostics.Process]::Start($child).Dispose()
                """;
            Assert.Throws<TimeoutException>(() => runner.Run("powershell.exe",
                ["-NoProfile", "-NonInteractive", "-Command", script], timeoutMs: 3000));
        }
        else
        {
            var script = $"sleep 2; sleep 2 {(stdout ? "2" : "1")}>/dev/null &";
            Assert.Throws<TimeoutException>(() => runner.Run("/bin/sh", ["-c", script], timeoutMs: 3000));
        }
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
