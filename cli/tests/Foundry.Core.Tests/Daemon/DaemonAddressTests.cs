// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;
using Foundry.Core.Errors;

namespace Foundry.Core.Tests.Daemon;

[Collection(nameof(EnvironmentCollection))]
public class DaemonAddressTests
{
    // -- Windows path computation ---------------------------------------

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("S-1-5-21-1234567890-1234567890-1234567890-1001", "foundry-cli-S-1-5-21-1234567890-1234567890-1234567890-1001")]
    [InlineData("S-1-5-18", "foundry-cli-S-1-5-18")] // LocalSystem SID
    [InlineData("S-1-5-21-0-0-0-500", "foundry-cli-S-1-5-21-0-0-0-500")]
    public void BuildWindowsPipeName_ProducesExpectedFormat(string sid, string expected)
    {
        Assert.Equal(expected, DaemonAddress.BuildWindowsPipeName(sid));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildWindowsPipeName_ThrowsOnEmpty()
    {
        Assert.Throws<ArgumentException>(() => DaemonAddress.BuildWindowsPipeName(""));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForCurrentUser_OnWindows_ReturnsNamedPipeKind()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // n/a — UDS path covered separately.
        }

        var addr = DaemonAddress.ForCurrentUser();

        Assert.Equal(DaemonAddress.AddressKind.WindowsNamedPipe, addr.Kind);
        Assert.StartsWith("foundry-cli-S-", addr.Value);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForCurrentUser_OnWindows_OnlyCheckoutBuildHonorsSmokePipe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string variable = "FOUNDRY_CLI_SMOKE_PIPE";
        var previous = Environment.GetEnvironmentVariable(variable);
        var smokeId = Guid.NewGuid().ToString("N");
        try
        {
            Environment.SetEnvironmentVariable(variable, smokeId);
            var address = DaemonAddress.ForCurrentUser();
#if FOUNDRY_CHECKOUT_SDK
            Assert.Equal($"foundry-cli-smoke-{smokeId}", address.Value);
#else
            Assert.StartsWith("foundry-cli-S-", address.Value);
#endif
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    // -- Unix path computation -----------------------------------------

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("/run/user/1000", "/home/alice/.foundry", "/run/user/1000/daemon.sock")]
    [InlineData(null, "/home/alice/.foundry", "/home/alice/.foundry/daemon.sock")]
    [InlineData("", "/home/alice/.foundry", "/home/alice/.foundry/daemon.sock")]
    [InlineData("/var/run/foundry", "/home/alice/.foundry", "/var/run/foundry/daemon.sock")]
    public void BuildUnixSocketPath_ResolvesPerXdgRule(string? xdg, string home, string expected)
    {
        // Only meaningful on POSIX where Path.Combine uses /; on Windows the
        // separator is \ and the assertion would spuriously fail. Skip on
        // Windows — the pure-function tests above cover the Linux/macOS path
        // shape that matters at the AF_UNIX layer.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(expected, DaemonAddress.BuildUnixSocketPath(xdg, home));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("r")]
    [Trait("Category", "Unit")]
    public void BuildUnixSocketPath_ResolvesRelativeOverrideBeforeCheckingSocketLimit(string? xdg)
    {
        var expected = Path.Combine(Environment.CurrentDirectory, xdg ?? "h", "daemon.sock");
        var limit = OperatingSystem.IsMacOS() ? DaemonAddress.MacOsSunPathMaxBytes : DaemonAddress.LinuxSunPathMaxBytes;
        if (System.Text.Encoding.UTF8.GetByteCount(expected) > limit)
        {
            Assert.Throws<PathTooLongException>(() => DaemonAddress.BuildUnixSocketPath(xdg, "h"));
        }
        else
        {
            Assert.Equal(expected, DaemonAddress.BuildUnixSocketPath(xdg, "h"));
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildUnixSocketPath_ThrowsWhenSunPathExceedsLinuxLimit()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return; // limit-specific test; macOS limit covered separately.
        }

        // Build a long enough fake path. Limit is 108 bytes, "/daemon.sock"
        // is 12 bytes, so a 100+ byte directory pushes over.
        var longDir = "/" + new string('a', 110);

        var ex = Assert.Throws<PathTooLongException>(() => DaemonAddress.BuildUnixSocketPath(null, longDir));
        Assert.Contains("Linux", ex.Message);
        Assert.Contains("108", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForCurrentUser_RelativeSocketPathTooLong_ReportsHowToFixIt()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const string variable = "XDG_RUNTIME_DIR";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            var limit = OperatingSystem.IsMacOS() ? DaemonAddress.MacOsSunPathMaxBytes : DaemonAddress.LinuxSunPathMaxBytes;
            Environment.SetEnvironmentVariable(variable, new string('a', limit - "/daemon.sock".Length));

            var ex = Assert.Throws<PermissionException>(() => DaemonAddress.ForCurrentUser());
            Assert.Equal(ErrorCode.FileIoError, ex.ErrorCode);
            Assert.Contains("AF_UNIX", ex.Message);
            Assert.Contains(variable, ex.Hint);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildUnixSocketPath_ThrowsWhenSunPathExceedsMacLimit()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var longDir = "/" + new string('a', 110);

        var ex = Assert.Throws<PathTooLongException>(() => DaemonAddress.BuildUnixSocketPath(null, longDir));
        Assert.Contains("macOS", ex.Message);
        Assert.Contains("104", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildUnixSocketPath_AcceptsBoundaryLengthPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var limit = OperatingSystem.IsMacOS()
            ? DaemonAddress.MacOsSunPathMaxBytes
            : DaemonAddress.LinuxSunPathMaxBytes;

        // Build a directory whose final path is exactly `limit` bytes.
        const string fileName = "/daemon.sock"; // 12 bytes
        var dirLen = limit - fileName.Length;
        var dir = "/" + new string('a', dirLen - 1);

        var path = DaemonAddress.BuildUnixSocketPath(null, dir);
        Assert.Equal(limit, System.Text.Encoding.UTF8.GetByteCount(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildUnixSocketPath_ThrowsOnEmptyHome()
    {
        Assert.Throws<ArgumentException>(() => DaemonAddress.BuildUnixSocketPath(null, ""));
    }
}
