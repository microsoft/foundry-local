// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Config;

namespace Foundry.Core.Tests.Config;

public class FoundryConfigTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Roundtrip_AllFields_PreservesValues()
    {
        var original = new FoundryConfig
        {
            ServerPort = 6001,
            CacheDirectory = "/tmp/cache",
            IdleTimeoutMinutes = 15,
            LogLevel = "debug",
        };

        var json = JsonSerializer.Serialize(original, FoundryConfigJsonContext.Default.FoundryConfig);
        var roundtripped = JsonSerializer.Deserialize(json, FoundryConfigJsonContext.Default.FoundryConfig);

        Assert.NotNull(roundtripped);
        Assert.Equal(6001, roundtripped!.ServerPort);
        Assert.Equal("/tmp/cache", roundtripped.CacheDirectory);
        Assert.Equal(15, roundtripped.IdleTimeoutMinutes);
        Assert.Equal("debug", roundtripped.LogLevel);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Roundtrip_EmptyConfig_ProducesEmptyObject()
    {
        var original = new FoundryConfig();

        var json = JsonSerializer.Serialize(original, FoundryConfigJsonContext.Default.FoundryConfig);
        var roundtripped = JsonSerializer.Deserialize(json, FoundryConfigJsonContext.Default.FoundryConfig);

        Assert.NotNull(roundtripped);
        Assert.Null(roundtripped!.ServerPort);
        Assert.Null(roundtripped.CacheDirectory);
        Assert.Null(roundtripped.IdleTimeoutMinutes);
        Assert.Null(roundtripped.LogLevel);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Serialization_OmitsNullProperties()
    {
        var partial = new FoundryConfig { ServerPort = 5273 };

        var json = JsonSerializer.Serialize(partial, FoundryConfigJsonContext.Default.FoundryConfig);

        Assert.Contains("server_port", json);
        Assert.DoesNotContain("cache_directory", json);
        Assert.DoesNotContain("idle_timeout_minutes", json);
        Assert.DoesNotContain("log_level", json);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Serialization_UsesSnakeCasePropertyNames()
    {
        var config = new FoundryConfig
        {
            ServerPort = 5273,
            CacheDirectory = "/c",
            IdleTimeoutMinutes = 30,
            LogLevel = "warn",
        };

        var json = JsonSerializer.Serialize(config, FoundryConfigJsonContext.Default.FoundryConfig);

        Assert.Contains("\"server_port\"", json);
        Assert.Contains("\"cache_directory\"", json);
        Assert.Contains("\"idle_timeout_minutes\"", json);
        Assert.Contains("\"log_level\"", json);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Clone_ProducesIndependentCopy()
    {
        var original = new FoundryConfig { ServerPort = 1234, CacheDirectory = "/orig", LogLevel = "debug" };
        var copy = original.Clone();
        copy.ServerPort = 9999;
        copy.CacheDirectory = "/changed";
        copy.LogLevel = "error";

        Assert.Equal(1234, original.ServerPort);
        Assert.Equal("/orig", original.CacheDirectory);
        Assert.Equal("debug", original.LogLevel);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DefaultServerPort_IsZero_ForOsAssignedEphemeral()
    {
        // 0 instructs Kestrel/Sockets to ask the OS for an ephemeral port at
        // bind time. The actual bound port is then surfaced through
        // daemon.web-urls / daemon.json. Keep the default explicit so a
        // regression that flips it to a fixed well-known port is loud.
        Assert.Equal(0, FoundryConfig.DefaultServerPort);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DefaultLogLevel_IsInfo()
    {
        Assert.Equal("info", FoundryConfig.DefaultLogLevel);
    }

}
