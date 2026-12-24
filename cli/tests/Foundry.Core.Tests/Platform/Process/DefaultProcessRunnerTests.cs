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
        var file = Path.GetFileName(typeof(DefaultProcessRunnerTests).Assembly.Location);
        var directory = Path.GetDirectoryName(typeof(DefaultProcessRunnerTests).Assembly.Location)!;
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, directory);
        var unsafePath = string.Join(Path.PathSeparator, "", ".", Environment.CurrentDirectory, relative);

        Assert.Throws<FileNotFoundException>(() => DefaultProcessRunner.ResolveExecutable(file, unsafePath));
        if (relative != ".")
        {
            Assert.Equal(Path.Combine(directory, file),
                DefaultProcessRunner.ResolveExecutable(file, unsafePath + Path.PathSeparator + directory));
        }
    }
}
