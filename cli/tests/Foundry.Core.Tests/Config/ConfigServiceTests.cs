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
        Assert.Contains("reset to defaults", warning);
        Assert.Null(config.ServerPort);
        Assert.Equal("{}", File.ReadAllText(_paths.ConfigFilePath).Trim());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Load_CorruptFile_DoesNotThrow_WhenWriteBackFails()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(_paths.ConfigFilePath, "{not valid json");

        // Hold a reader lock that allows concurrent reads but blocks the
        // write-back, so Save() inside the corrupt-file handler fails.
        using var reader = new FileStream(
            _paths.ConfigFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var warnings = new List<string>();
        var service = new ConfigService(_paths, onCorruptFile: warnings.Add);

        var config = service.Load();

        Assert.Null(config.ServerPort);
        Assert.Equal(2, warnings.Count);
        Assert.Contains("malformed", warnings[0]);
        Assert.Contains("could not be written back", warnings[1]);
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
