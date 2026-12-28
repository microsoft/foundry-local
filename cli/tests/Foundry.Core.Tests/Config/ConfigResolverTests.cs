// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;
using Foundry.Core.Errors;

namespace Foundry.Core.Tests.Config;

public class ConfigResolverTests
{
    private static (ConfigResolver resolver, InMemoryConfigService config, FakeEnv env) Build()
    {
        var config = new InMemoryConfigService();
        var env = new FakeEnv();
        return (new ConfigResolver(config, env), config, env);
    }

    // ---------------------------------------------------------------------
    // Server port
    // ---------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void Port_NoSources_ReturnsBuiltInDefault()
    {
        var (resolver, _, _) = Build();
        Assert.Equal(FoundryConfig.DefaultServerPort, resolver.ResolveServerPort());
        Assert.Null(resolver.ResolveServerPortOverride());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Port_ConfigOnly_ReturnsConfigValue()
    {
        var (resolver, config, _) = Build();
        config.Stored.ServerPort = 6001;

        Assert.Equal(6001, resolver.ResolveServerPort());
        Assert.Equal(6001, resolver.ResolveServerPortOverride());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Port_EnvOverridesConfig()
    {
        var (resolver, config, env) = Build();
        config.Stored.ServerPort = 6001;
        env[EnvironmentVariables.ServerPort] = "7002";

        Assert.Equal(7002, resolver.ResolveServerPort());
        Assert.Equal(7002, resolver.ResolveServerPortOverride());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Port_CliOverridesEnvAndConfig()
    {
        var (resolver, config, env) = Build();
        config.Stored.ServerPort = 6001;
        env[EnvironmentVariables.ServerPort] = "7002";

        Assert.Equal(8003, resolver.ResolveServerPort(cliOverride: 8003));
        Assert.Equal(8003, resolver.ResolveServerPortOverride(cliOverride: 8003));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Port_Zero_IsAllowedForEphemeralBinding()
    {
        var (resolver, _, env) = Build();
        env[EnvironmentVariables.ServerPort] = "0";

        Assert.Equal(0, resolver.ResolveServerPort());
        Assert.Equal(0, resolver.ResolveServerPortOverride());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Port_NonNumericEnv_Throws()
    {
        var (resolver, _, env) = Build();
        env[EnvironmentVariables.ServerPort] = "not-a-number";

        var ex = Assert.Throws<FoundryException>(() => resolver.ResolveServerPort());
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Port_OutOfRangeEnv_Throws()
    {
        var (resolver, _, env) = Build();
        env[EnvironmentVariables.ServerPort] = "70000";

        var ex = Assert.Throws<FoundryException>(() => resolver.ResolveServerPort());
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    // ---------------------------------------------------------------------
    // Cache directory
    // ---------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void CacheDirectory_PrecedenceCliThenConfig()
    {
        var (resolver, config, _) = Build();
        Assert.Null(resolver.ResolveCacheDirectory());

        config.Stored.CacheDirectory = "/var/cache/foundry";
        Assert.Equal("/var/cache/foundry", resolver.ResolveCacheDirectory());

        Assert.Equal("/tmp/x", resolver.ResolveCacheDirectory(cliOverride: "/tmp/x"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IdleTimeout_ConfigAndCliResolveToTimeSpan()
    {
        var (resolver, config, _) = Build();
        Assert.Null(resolver.ResolveIdleTimeout());

        config.Stored.IdleTimeoutMinutes = 15;
        Assert.Equal(TimeSpan.FromMinutes(15), resolver.ResolveIdleTimeout());

        Assert.Equal(TimeSpan.FromMinutes(3), resolver.ResolveIdleTimeout(cliOverrideMinutes: 3));
        Assert.Null(resolver.ResolveIdleTimeout(cliOverrideMinutes: 0));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IdleTimeout_ConfigZeroDisablesBuiltInDefault()
    {
        var (resolver, config, _) = Build();
        config.Stored.IdleTimeoutMinutes = 0;

        Assert.Null(resolver.ResolveIdleTimeout());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void LogLevel_DefaultsToInfo()
    {
        var (resolver, _, _) = Build();

        Assert.Equal(FoundryConfig.DefaultLogLevel, resolver.ResolveLogLevel());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("DEBUG", "debug")]
    [InlineData("warn", "warn")]
    public void LogLevel_CliOverrideWinsAndNormalizes(string value, string expected)
    {
        var (resolver, config, _) = Build();
        config.Stored.LogLevel = "error";

        Assert.Equal(expected, resolver.ResolveLogLevel(value));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void LogLevel_ConfigOnly_ReturnsConfigValue()
    {
        var (resolver, config, _) = Build();
        config.Stored.LogLevel = "debug";

        Assert.Equal("debug", resolver.ResolveLogLevel());
    }

    // ---------------------------------------------------------------------
    // NO_COLOR / FORCE_COLOR
    // ---------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public void NoColor_FalseWhenUnset()
    {
        var (resolver, _, _) = Build();
        Assert.False(resolver.ResolveNoColor());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("true")]
    public void NoColor_TrueForAnyValue(string value)
    {
        var (resolver, _, env) = Build();
        env[EnvironmentVariables.NoColor] = value;

        Assert.True(resolver.ResolveNoColor());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ForceColor_FalseWhenUnset()
    {
        var (resolver, _, _) = Build();
        Assert.False(resolver.ResolveForceColor());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("true")]
    public void ForceColor_TrueForAnyValue(string value)
    {
        var (resolver, _, env) = Build();
        env[EnvironmentVariables.ForceColor] = value;

        Assert.True(resolver.ResolveForceColor());
    }

    /// <summary>
    /// In-memory <see cref="IConfigService"/> stub. Avoids touching disk so the
    /// resolver tests stay pure unit tests; <see cref="ConfigServiceTests"/>
    /// already covers the file-I/O path end-to-end.
    /// </summary>
    private sealed class InMemoryConfigService : IConfigService
    {
        public FoundryConfig Stored { get; } = new();

        public FoundryConfig Load() => Stored.Clone();
        public void Save(FoundryConfig config)
        {
            Stored.ServerPort = config.ServerPort;
            Stored.CacheDirectory = config.CacheDirectory;
            Stored.IdleTimeoutMinutes = config.IdleTimeoutMinutes;
            Stored.LogLevel = config.LogLevel;
        }
        public string? Get(string key) => throw new NotImplementedException();
        public void Set(string key, string value) => throw new NotImplementedException();
        public void Reset(string? key = null) => throw new NotImplementedException();
    }
}
