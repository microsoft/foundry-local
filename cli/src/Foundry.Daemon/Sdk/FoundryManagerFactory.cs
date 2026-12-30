// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SdkLogLevel = Microsoft.AI.Foundry.Local.LogLevel;

namespace Foundry.Daemon.Sdk;

/// <summary>
/// Lazy factory for the process-wide Foundry Local manager instance.
/// </summary>
internal sealed class FoundryManagerFactory : IFoundryManagerFactory
{
    private readonly Lazy<Task<FoundryLocalManager>> _manager;
    private readonly int _port;
    private readonly string? _modelCacheDir;
    private readonly LogLevel _sdkLogLevel;
    private readonly string? _logsDir;
    private readonly ILogger _logger;
    private WindowsCudaRuntimeSearchPath? _cudaRuntimeSearchPath;
    private DirectoryInfo? _temporaryLogsDirectory;
    private int _disposed;

    public FoundryManagerFactory()
        : this(DefaultPort, modelCacheDir: null)
    {
    }

    public FoundryManagerFactory(
        int port,
        string? modelCacheDir = null,
        LogLevel sdkLogLevel = LogLevel.Info,
        string? logsDir = null,
        ILogger? logger = null)
    {
        _port = port;
        _modelCacheDir = string.IsNullOrWhiteSpace(modelCacheDir) ? null : modelCacheDir;
        _sdkLogLevel = sdkLogLevel;
        _logsDir = string.IsNullOrWhiteSpace(logsDir) ? null : logsDir;
        _logger = logger ?? NullLogger.Instance;
        _manager = new Lazy<Task<FoundryLocalManager>>(
            InitializeAsync,
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal bool IsInitialized => _manager.IsValueCreated;

    public Task<FoundryLocalManager> GetAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        cancellationToken.ThrowIfCancellationRequested();
        return _manager.Value.WaitAsync(cancellationToken);
    }

    private async Task<FoundryLocalManager> InitializeAsync()
    {
        FoundryLocalManager? manager = null;
        try
        {
            _cudaRuntimeSearchPath = WindowsCudaRuntimeSearchPath.Create(_logger);
            var configuration = CreateConfiguration(_port, _modelCacheDir, _sdkLogLevel, ResolveLogsDirectory());
            await FoundryLocalManager.CreateAsync(configuration, _logger).ConfigureAwait(false);
            manager = FoundryLocalManager.Instance;
            return manager;
        }
        catch
        {
            manager?.Dispose();
            _cudaRuntimeSearchPath?.Dispose();
            throw;
        }
    }

    internal string ResolveLogsDirectory()
    {
        var directory = _logsDir ?? DaemonPaths.GetLogsDirectory();
        try
        {
            Directory.CreateDirectory(directory);
            using var probe = new FileStream(Path.Combine(directory, $".write-test-{Guid.NewGuid():N}"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            ProbeDailyLogFile(directory);
            return directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The pinned SDK uses its default log path if LogsDir is omitted.
            _temporaryLogsDirectory ??= Directory.CreateTempSubdirectory("foundry-sdk-logs-");
            _logger.LogWarning(ex, "SDK log directory {LogDirectory} is unavailable; using {TemporaryDirectory}.",
                directory, _temporaryLogsDirectory.FullName);
            return _temporaryLogsDirectory.FullName;
        }
    }

    private static void ProbeDailyLogFile(string directory)
    {
        // The SDK's spdlog daily sink names its files using the local date.
        var date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"foundry_local_{date}.log");
        try
        {
            using var logFile = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (FileNotFoundException) when (new FileInfo(path).LinkTarget is null)
        {
            // Only a genuinely absent log can be assumed creatable in the writable directory.
        }
    }

    internal static Configuration CreateConfiguration(
        int port = DefaultPort,
        string? modelCacheDir = null,
        LogLevel logLevel = LogLevel.Info,
        string? logsDir = null)
    {
        logsDir = string.IsNullOrWhiteSpace(logsDir) ? DaemonPaths.GetLogsDirectory() : logsDir;
        var configuration = new Configuration
        {
            AppName = "foundry",
#if FOUNDRY_CHECKOUT_SDK
            AppDataDir = Environment.GetEnvironmentVariable("FOUNDRY_CLI_SMOKE") == "1"
                ? DaemonPaths.GetHome()
                : null,
#endif
            ModelCacheDir = modelCacheDir,
            LogsDir = logsDir,
            LogLevel = ToSdkLogLevel(logLevel),
            Web = new Configuration.WebService
            {
                Urls = $"http://127.0.0.1:{port}",
            },
        };
        return configuration;
    }

    private static SdkLogLevel ToSdkLogLevel(LogLevel logLevel) => logLevel switch
    {
        LogLevel.Debug => SdkLogLevel.Debug,
        LogLevel.Info => SdkLogLevel.Information,
        LogLevel.Warn => SdkLogLevel.Warning,
        LogLevel.Error => SdkLogLevel.Error,
        _ => SdkLogLevel.Warning,
    };

    /// <summary>
    /// Default port used by the SDK's OpenAI-compatible web service when no
    /// <c>--port</c> override is provided. Mirrors
    /// <see cref="FoundryConfig.DefaultServerPort"/> — <c>0</c> asks the OS to
    /// assign an ephemeral port at bind time, and the actual port is reflected
    /// in <see cref="Microsoft.AI.Foundry.Local.FoundryLocalManager.Urls"/>
    /// (and surfaced through <c>daemon.web-urls</c> / <c>daemon.json</c>) once
    /// <c>StartWebServiceAsync</c> has bound.
    /// </summary>
    internal const int DefaultPort = FoundryConfig.DefaultServerPort;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            if (_manager.IsValueCreated && !_manager.Value.IsFaulted)
            {
                var manager = await _manager.Value.ConfigureAwait(false);
                manager.Dispose();
            }
        }
        finally
        {
            _cudaRuntimeSearchPath?.Dispose();
            try
            {
                _temporaryLogsDirectory?.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove temporary SDK logs.");
            }
        }
    }
}
