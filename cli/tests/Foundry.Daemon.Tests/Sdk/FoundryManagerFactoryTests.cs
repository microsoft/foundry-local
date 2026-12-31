// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Foundry.Daemon.Sdk;

namespace Foundry.Daemon.Tests.Sdk;

public sealed class FoundryManagerFactoryTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void CreateConfiguration_ConfiguresSdkWebService()
    {
        var configuration = FoundryManagerFactory.CreateConfiguration();

        Assert.Equal("foundry", configuration.AppName);
        Assert.Equal(Microsoft.AI.Foundry.Local.LogLevel.Information, configuration.LogLevel);
        Assert.Equal(Foundry.Core.Daemon.DaemonPaths.GetLogsDirectory(), configuration.LogsDir);
        var web = Assert.IsType<Microsoft.AI.Foundry.Local.Configuration.WebService>(configuration.Web);
        // Default mirrors FoundryConfig.DefaultServerPort (0 = OS-assigned
        // ephemeral). The bound port is surfaced via manager.Urls after
        // StartWebServiceAsync binds.
        Assert.Equal($"http://127.0.0.1:{Foundry.Core.Config.FoundryConfig.DefaultServerPort}", web.Urls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateConfiguration_ConfiguresModelCacheDirectory()
    {
        var configuration = FoundryManagerFactory.CreateConfiguration(modelCacheDir: @"C:\Models");

        Assert.Equal(@"C:\Models", configuration.ModelCacheDir);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateConfiguration_ConfiguresSdkLogging_WhenLogLevelProvided()
    {
        var configuration = FoundryManagerFactory.CreateConfiguration(logLevel: Foundry.Daemon.LogLevel.Debug);

        Assert.Equal(Microsoft.AI.Foundry.Local.LogLevel.Debug, configuration.LogLevel);
        Assert.Equal(Foundry.Core.Daemon.DaemonPaths.GetLogsDirectory(), configuration.LogsDir);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateConfiguration_UsesSuppliedLogsDirectory()
    {
        var configuration = FoundryManagerFactory.CreateConfiguration(logsDir: @"C:\Logs");

        Assert.Equal(@"C:\Logs", configuration.LogsDir);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveLogsDirectory_UsesWritableFallbackWhenConfiguredPathIsBlocked()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"log-test-{Guid.NewGuid():N}");
        File.WriteAllText(directory, "not a directory");
        string fallback;
        try
        {
            await using (var factory = new FoundryManagerFactory(port: 0, logsDir: directory))
            {
                fallback = factory.ResolveLogsDirectory();
                Assert.NotEqual(directory, fallback);
                File.WriteAllText(Path.Combine(fallback, "sdk.log"), "test log");
            }

            Assert.False(Directory.Exists(fallback));
            Assert.Equal("not a directory", File.ReadAllText(directory));
        }
        finally
        {
            File.Delete(directory);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveLogsDirectory_UsesFallbackWhenDailyLogPathIsADirectory()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"log-test-{Guid.NewGuid():N}");
        var dailyLog = GetDailyLogPath(directory);
        Directory.CreateDirectory(dailyLog);
        try
        {
            await using var factory = new FoundryManagerFactory(port: 0, logsDir: directory);

            Assert.NotEqual(directory, factory.ResolveLogsDirectory());
            Assert.Equal(new[] { dailyLog }, Directory.GetFileSystemEntries(directory));
            Assert.True(Directory.Exists(dailyLog));
        }
        finally
        {
            Directory.Delete(dailyLog);
            Directory.Delete(directory);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResolveLogsDirectory_UsesFallbackWithoutReplacingDanglingDailyLogLink()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"log-test-{Guid.NewGuid():N}");
        var dailyLog = GetDailyLogPath(directory);
        var relativeTarget = Path.Combine("missing", "sdk.log");
        Directory.CreateDirectory(directory);
        try
        {
            try
            {
                File.CreateSymbolicLink(dailyLog, relativeTarget);
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
            {
                return; // Windows symlink creation requires Developer Mode or the symlink privilege.
            }

            await using var factory = new FoundryManagerFactory(port: 0, logsDir: directory);

            Assert.NotEqual(directory, factory.ResolveLogsDirectory());
            Assert.Equal(relativeTarget, new FileInfo(dailyLog).LinkTarget);
            Assert.False(Directory.Exists(Path.Combine(directory, "missing")));
        }
        finally
        {
            File.Delete(dailyLog);
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task ResolveLogsDirectory_PreservesConfiguredDirectoryWhenWritable(bool existingLog)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"log-test-{Guid.NewGuid():N}");
        var dailyLog = GetDailyLogPath(directory);
        Directory.CreateDirectory(directory);
        try
        {
            if (existingLog)
            {
                File.WriteAllText(dailyLog, "existing log");
            }

            await using (var factory = new FoundryManagerFactory(port: 0, logsDir: directory))
            {
                Assert.Equal(directory, factory.ResolveLogsDirectory());
            }

            var entries = Directory.GetFileSystemEntries(directory);
            if (existingLog)
            {
                Assert.Equal(new[] { dailyLog }, entries);
                Assert.Equal("existing log", File.ReadAllText(dailyLog));
            }
            else
            {
                Assert.Empty(entries);
            }
        }
        finally
        {
            File.Delete(dailyLog);
            Directory.Delete(directory);
        }
    }

    private static string GetDailyLogPath(string directory)
    {
        var date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return Path.Combine(directory, $"foundry_local_{date}.log");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsInitialized_Is_False_Before_GetAsync_Is_Called()
    {
        var factory = new FoundryManagerFactory();

        Assert.False(factory.IsInitialized);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_Without_Init_Does_Not_Initialize()
    {
        var factory = new FoundryManagerFactory();

        await factory.DisposeAsync();

        Assert.False(factory.IsInitialized);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_Is_Idempotent()
    {
        var factory = new FoundryManagerFactory();

        await factory.DisposeAsync();
        await factory.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_After_Dispose_Throws_ObjectDisposedException()
    {
        var factory = new FoundryManagerFactory();

        await factory.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => factory.GetAsync());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_With_Cancelled_Token_Throws_OperationCanceled()
    {
        var factory = new FoundryManagerFactory();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => factory.GetAsync(cts.Token));

        Assert.False(factory.IsInitialized);
    }
}
