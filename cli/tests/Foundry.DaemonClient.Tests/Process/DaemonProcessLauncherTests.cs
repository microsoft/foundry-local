// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.ComponentModel;
using Foundry.Core.Errors;
using Foundry.DaemonClient.Process;

namespace Foundry.DaemonClient.Tests.Process;

public class DaemonProcessLauncherTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Spawn_ResolvesPath_FromCurrentProcessDirectory()
    {
        var launcher = new RecordingLauncher(returnPid: 4242);

        var sut = new DaemonProcessLauncher(launcher, () => Path.Combine(AppContext.BaseDirectory, "foundry"));

        var pid = sut.Spawn(arguments: new[] { "--foreground" });

        Assert.Equal(4242, pid);
        Assert.Single(launcher.Calls);
        var call = launcher.Calls[0];
        Assert.Equal(
            Path.Combine(AppContext.BaseDirectory, DaemonProcessLauncher.ExecutableName),
            call.Path);
        Assert.Equal(new[] { "--foreground" }, call.Arguments.ToArray());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Spawn_DefaultArguments_AreEmpty()
    {
        var launcher = new RecordingLauncher(returnPid: 1);

        var sut = new DaemonProcessLauncher(launcher, () => Path.Combine(AppContext.BaseDirectory, "foundry"));

        sut.Spawn();

        Assert.Empty(launcher.Calls[0].Arguments);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ResolveDaemonPath_ThrowsDaemonUnreachable_WhenProcessPathMissing()
    {
        var sut = new DaemonProcessLauncher(new RecordingLauncher(returnPid: 1), () => null);

        var ex = Assert.Throws<DaemonUnreachableException>(() => sut.ResolveDaemonPath());
        Assert.Contains("ProcessPath", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Launch_ThrowsDaemonUnreachable_WhenExecutableMissing()
    {
        var sut = new SystemProcessLauncher();

        var missing = Path.Combine(AppContext.BaseDirectory, "definitely-not-here-foundrylocald.exe");

        var ex = Assert.Throws<DaemonUnreachableException>(
            () => sut.Launch(missing, Array.Empty<string>(), CancellationToken.None));

        Assert.Contains("not found", ex.Message);
        Assert.Contains("reinstall", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Launch_PreservesWin32Exception_WhenProcessStartFails()
    {
        var native = new Win32Exception(2, "cannot start");
        var sut = new SystemProcessLauncher(_ => throw native);
        var existingFile = Path.GetTempFileName();
        try
        {
            var ex = Assert.Throws<DaemonUnreachableException>(
                () => sut.Launch(existingFile, Array.Empty<string>(), CancellationToken.None));

            Assert.Same(native, ex.InnerException);
            Assert.Contains("cannot start", ex.Message);
        }
        finally
        {
            File.Delete(existingFile);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Launch_HonoursCancellation()
    {
        var sut = new SystemProcessLauncher();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            sut.Launch(
                Path.Combine(AppContext.BaseDirectory, "anything.exe"),
                Array.Empty<string>(),
                cts.Token));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Launch_DoesNotRedirectStdio_AndUsesShellExecuteOnWindows()
    {
        // Regression (Windows): if the daemon inherits the CLI's stdout/stderr, a
        // piped or captured invocation (e.g. `out=$(foundry server start)`) hangs on
        // EOF until the daemon exits. On Windows we therefore spawn via ShellExecute
        // (which passes no handles) and never redirect stdio (redirection forces
        // bInheritHandles and leaks the CLI's stdout handle to the daemon). On
        // non-Windows a shell wrapper detaches the daemon's standard streams.
        System.Diagnostics.ProcessStartInfo? captured = null;
        var sut = new SystemProcessLauncher(psi => { captured = psi; return null; });
        var existingFile = Path.GetTempFileName();
        try
        {
            Assert.Throws<DaemonUnreachableException>(
                () => sut.Launch(existingFile, Array.Empty<string>(), CancellationToken.None));

            Assert.NotNull(captured);
            Assert.False(captured!.RedirectStandardOutput);
            Assert.False(captured.RedirectStandardError);
            Assert.False(captured.RedirectStandardInput);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(captured.UseShellExecute);
            }
            else
            {
                Assert.False(captured.UseShellExecute);
                Assert.Equal("/bin/sh", captured.FileName);
                Assert.Equal(existingFile, captured.ArgumentList[^1]);
            }
        }
        finally
        {
            File.Delete(existingFile);
        }
    }

    private sealed class RecordingLauncher : IProcessLauncher
    {
        private readonly int _returnPid;
        public List<(string Path, IReadOnlyList<string> Arguments)> Calls { get; } = new();

        public RecordingLauncher(int returnPid) => _returnPid = returnPid;

        public int Launch(string executablePath, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            Calls.Add((executablePath, arguments));
            return _returnPid;
        }
    }
}
