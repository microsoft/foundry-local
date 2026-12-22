// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using Foundry.Core.Platform.Process;

namespace Foundry.Core.Tests.Platform.Process;

public class DefaultProcessRunnerTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public void Start_BogusExecutable_ThrowsWin32Exception()
    {
        // Probes the production process-spawning path: a non-existent filename
        // surfaces as Win32Exception (ENOENT / "The system cannot find the file specified")
        // from Process.Start, which Start must propagate (no swallowing).
        var runner = new DefaultProcessRunner();

        var ex = Assert.ThrowsAny<Exception>(() =>
            runner.Start(
                "this-executable-definitely-does-not-exist-foundry-test",
                Array.Empty<string>(),
                useShellExecute: false));

        // .NET surfaces a missing executable as Win32Exception on every platform we ship on.
        Assert.IsType<Win32Exception>(ex);
    }
}
