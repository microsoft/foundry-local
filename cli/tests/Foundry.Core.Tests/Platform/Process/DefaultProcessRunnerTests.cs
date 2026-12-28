// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform.Process;

namespace Foundry.Core.Tests.Platform.Process;

public class DefaultProcessRunnerTests
{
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
