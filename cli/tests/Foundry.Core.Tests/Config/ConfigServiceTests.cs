// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;
using Foundry.Core.Errors;

namespace Foundry.Core.Tests.Config;

public class ConfigServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly TestPathProvider _paths;

    public ConfigServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "foundry-cfg-tests-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_MissingFile_ReturnsEmptyConfig()
    {
        var service = new ConfigService(_paths);

        var config = service.Load();

        Assert.NotNull(config);
        Assert.Null(config.ServerPort);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Save_ThenLoad_RoundtripsAllFields()
    {
        var service = new ConfigService(_paths);
        service.Save(new FoundryConfig
        {
            ServerPort = 5500,
            CacheDirectory = "/var/cache/foundry",
            IdleTimeoutMinutes = 15,
            LogLevel = "debug",
        });

        var loaded = service.Load();

        Assert.Equal(5500, loaded.ServerPort);
        Assert.Equal("/var/cache/foundry", loaded.CacheDirectory);
        Assert.Equal(15, loaded.IdleTimeoutMinutes);
        Assert.Equal("debug", loaded.LogLevel);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Save_CreatesParentDirectory()
    {
        Assert.False(Directory.Exists(_tempDir));
        var service = new ConfigService(_paths);

        service.Save(new FoundryConfig { ServerPort = 6001 });

        Assert.True(File.Exists(_paths.ConfigFilePath));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_CorruptFile_InvokesWarningAndReturnsDefaults()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(_paths.ConfigFilePath, "{not valid json");
        string? warning = null;
        var service = new ConfigService(_paths, onCorruptFile: msg => warning = msg);

        var config = service.Load();

        Assert.NotNull(warning);
        Assert.Contains("malformed", warning);
        Assert.Contains("without modifying", warning);
        Assert.Null(config.ServerPort);
        Assert.Equal("{not valid json", File.ReadAllText(_paths.ConfigFilePath));
        Assert.Single(Directory.GetFiles(_tempDir));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Reset_PreservesMalformedFileBeforeReplacingIt()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(_paths.ConfigFilePath, "{not valid json");

        var warnings = new List<string>();
        var service = new ConfigService(_paths, onCorruptFile: warnings.Add);

        service.Reset();

        var backup = Assert.Single(Directory.GetFiles(_tempDir, "config.json.*.bad"));
        Assert.Equal("{not valid json", File.ReadAllText(backup));
        Assert.Equal("{}", File.ReadAllText(_paths.ConfigFilePath).Trim());
        Assert.Contains(backup, Assert.Single(warnings));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Save_ThroughRelativeSymlink_PreservesLinkAndBacksUpMalformedTarget()
    {
        var targets = Directory.CreateDirectory(Path.Combine(_tempDir, "targets")).FullName;
        var target = Path.Combine(targets, new string('s', 225) + ".json");
        var relativeTarget = Path.GetRelativePath(_tempDir, target);
        File.WriteAllText(target, "{not valid json");
        try
        {
            File.CreateSymbolicLink(_paths.ConfigFilePath, relativeTarget);
        }
        catch (IOException ex) when (WindowsSymlinkPrivilegeUnavailable(ex))
        {
            return; // ERROR_PRIVILEGE_NOT_HELD on Windows without symlink privileges.
        }

        new ConfigService(_paths).Save(new FoundryConfig { ServerPort = 6001 });

        Assert.Equal(relativeTarget, new FileInfo(_paths.ConfigFilePath).LinkTarget);
        Assert.Equal(6001, new ConfigService(_paths).Load().ServerPort);
        var backup = Assert.Single(Directory.GetFiles(targets, "*.bad"));
        Assert.Equal("{not valid json", File.ReadAllText(backup));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Save_ThroughDanglingUnixParentRelativeLink_PreservesLinkAndCreatesTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var configDir = Directory.CreateDirectory(Path.Combine(_tempDir, "config")).FullName;
        var paths = new TestPathProvider(configDir);
        var relativeTarget = Path.Combine("..", "settings.json");
        File.CreateSymbolicLink(paths.ConfigFilePath, relativeTarget);
        new ConfigService(paths).Save(new FoundryConfig { ServerPort = 6001 });

        Assert.Equal(relativeTarget, new FileInfo(paths.ConfigFilePath).LinkTarget);
        Assert.True(File.Exists(Path.Combine(_tempDir, "settings.json")));
        Assert.Equal(6001, new ConfigService(paths).Load().ServerPort);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Save_ThroughLongWindowsDanglingLinkChain_FailsWithoutChangingEitherLink()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var parent = Directory.CreateDirectory(Path.Combine(_tempDir, new string('a', 130), new string('b', 130))).FullName;
        var configDir = Directory.CreateDirectory(Path.Combine(parent, "config")).FullName;
        var paths = new TestPathProvider(configDir);
        var intermediate = Path.Combine(parent, "intermediate.json");
        var relativeTarget = Path.Combine("..", "intermediate.json");
        try
        {
            File.CreateSymbolicLink(intermediate, "settings.json");
            File.CreateSymbolicLink(paths.ConfigFilePath, relativeTarget);
        }
        catch (IOException ex) when (WindowsSymlinkPrivilegeUnavailable(ex))
        {
            return;
        }

        var service = new ConfigService(paths);
        var error = Assert.Throws<FoundryException>(() => service.Save(new FoundryConfig { ServerPort = 6001 }));

        Assert.Equal(ErrorCode.FileIoError, error.ErrorCode);
        Assert.Equal(relativeTarget, new FileInfo(paths.ConfigFilePath).LinkTarget);
        Assert.Equal("settings.json", new FileInfo(intermediate).LinkTarget);
        Assert.False(File.Exists(Path.Combine(parent, "settings.json")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Save_ThroughSymlinkedDirectory_ResolvesParentRelativeToActualDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var targetParent = Directory.CreateDirectory(Path.Combine(_tempDir, "actual")).FullName;
        var configDir = Directory.CreateDirectory(Path.Combine(targetParent, "config")).FullName;
        var alias = Path.Combine(_tempDir, "alias");
        Directory.CreateSymbolicLink(alias, configDir);
        var paths = new TestPathProvider(alias);
        File.CreateSymbolicLink(Path.Combine(configDir, "config.json"), "../settings.json");
        File.WriteAllText(Path.Combine(targetParent, "settings.json"), "{}");
        var unrelated = Path.Combine(_tempDir, "settings.json");
        File.WriteAllText(unrelated, "{}");

        new ConfigService(paths).Save(new FoundryConfig { ServerPort = 6001 });

        Assert.Equal(6001, new ConfigService(paths).Load().ServerPort);
        Assert.Equal("../settings.json", new FileInfo(paths.ConfigFilePath).LinkTarget);
        Assert.Equal("{}", File.ReadAllText(unrelated));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Save_ThroughSymlinkWithTrailingSlash_DoesNotReplaceRegularFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_tempDir);
        var target = Path.Combine(_tempDir, "settings.json");
        File.WriteAllText(target, "{}");
        File.CreateSymbolicLink(_paths.ConfigFilePath, "settings.json/");

        var service = new ConfigService(_paths);
        var error = Assert.Throws<FoundryException>(() => service.Save(new FoundryConfig { ServerPort = 6001 }));

        Assert.Equal(ErrorCode.FileIoError, error.ErrorCode);
        Assert.Equal("{}", File.ReadAllText(target));
        Assert.Equal("settings.json/", new FileInfo(_paths.ConfigFilePath).LinkTarget);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_ReturnsDetachedSnapshot()
    {
        var service = new ConfigService(_paths);
        service.Save(new FoundryConfig { CacheDirectory = "/orig" });

        var loaded = service.Load();
        loaded.CacheDirectory = "/mutated";

        Assert.Equal("/orig", service.Load().CacheDirectory);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Get_KnownKey_ReturnsStoredValue()
    {
        var service = new ConfigService(_paths);
        service.Save(new FoundryConfig { ServerPort = 6001, CacheDirectory = "/c", LogLevel = "warn" });

        Assert.Equal("6001", service.Get(ConfigKeys.Port));
        Assert.Equal("/c", service.Get(ConfigKeys.CacheDirectory));
        Assert.Null(service.Get(ConfigKeys.IdleTimeoutMinutes));
        Assert.Equal("warn", service.Get(ConfigKeys.LogLevel));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Get_UnknownKey_ThrowsInvalidArgument()
    {
        var service = new ConfigService(_paths);

        var ex = Assert.Throws<FoundryException>(() => service.Get("bogus"));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Set_PortKey_ParsesInteger()
    {
        var service = new ConfigService(_paths);

        service.Set(ConfigKeys.Port, "5274");

        Assert.Equal(5274, service.Load().ServerPort);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Set_PortKey_AllowsZeroForEphemeralBinding()
    {
        var service = new ConfigService(_paths);

        service.Set(ConfigKeys.Port, "0");

        Assert.Equal(0, service.Load().ServerPort);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("DEBUG", "debug")]
    [InlineData(" info ", "info")]
    [InlineData("warn", "warn")]
    [InlineData("error", "error")]
    public void Set_LogLevelKey_NormalizesValue(string value, string expected)
    {
        var service = new ConfigService(_paths);

        service.Set(ConfigKeys.LogLevel, value);

        Assert.Equal(expected, service.Load().LogLevel);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Set_InvalidLogLevel_Throws()
    {
        var service = new ConfigService(_paths);

        var ex = Assert.Throws<FoundryException>(() => service.Set(ConfigKeys.LogLevel, "trace"));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("not-a-number")]
    [InlineData("-1")]
    [InlineData("70000")]
    public void Set_InvalidPort_Throws(string value)
    {
        var service = new ConfigService(_paths);

        var ex = Assert.Throws<FoundryException>(() => service.Set(ConfigKeys.Port, value));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Set_UnknownKey_Throws()
    {
        var service = new ConfigService(_paths);

        var ex = Assert.Throws<FoundryException>(() => service.Set("bogus", "value"));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Reset_SingleKey_ClearsOnlyThatKey()
    {
        var service = new ConfigService(_paths);
        service.Save(new FoundryConfig { ServerPort = 6001, CacheDirectory = "/c", LogLevel = "debug" });

        service.Reset(ConfigKeys.LogLevel);

        var loaded = service.Load();
        Assert.Null(loaded.LogLevel);
        Assert.Equal("/c", loaded.CacheDirectory);
        Assert.Equal(6001, loaded.ServerPort);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Reset_NullKey_ClearsAll()
    {
        var service = new ConfigService(_paths);
        service.Save(new FoundryConfig { ServerPort = 6001, CacheDirectory = "/x", IdleTimeoutMinutes = 10, LogLevel = "debug" });

        service.Reset(null);

        var loaded = service.Load();
        Assert.Null(loaded.ServerPort);
        Assert.Null(loaded.CacheDirectory);
        Assert.Null(loaded.IdleTimeoutMinutes);
        Assert.Null(loaded.LogLevel);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Reset_UnknownKey_Throws()
    {
        var service = new ConfigService(_paths);

        Assert.Throws<FoundryException>(() => service.Reset("bogus"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OnDiskFile_OmitsUnsetKeys()
    {
        var service = new ConfigService(_paths);
        service.Set(ConfigKeys.Port, "6001");

        var raw = File.ReadAllText(_paths.ConfigFilePath);
        Assert.Contains("server_port", raw);
        Assert.DoesNotContain("cache_directory", raw);
        Assert.DoesNotContain("idle_timeout_minutes", raw);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("15", 15)]
    [InlineData("0", 0)]
    [InlineData("null", 0)]
    [InlineData("off", 0)]
    public void Set_IdleTimeout_ParsesValue(string value, int? expected)
    {
        var service = new ConfigService(_paths);

        service.Set(ConfigKeys.IdleTimeoutMinutes, value);

        Assert.Equal(expected, service.Load().IdleTimeoutMinutes);
    }

    private static bool WindowsSymlinkPrivilegeUnavailable(IOException error) =>
        OperatingSystem.IsWindows() && error.HResult == unchecked((int)0x80070522) &&
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true";

    private sealed class TestPathProvider : IConfigPathProvider
    {
        public TestPathProvider(string dir)
        {
            ConfigDirectory = dir;
            ConfigFilePath = Path.Combine(dir, "config.json");
        }
        public string ConfigDirectory { get; }
        public string ConfigFilePath { get; }
    }
}
