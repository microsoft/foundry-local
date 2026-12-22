// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;
using Foundry.Core.Errors;

namespace Foundry.Core.Config;

/// <summary>
/// File-backed <see cref="IConfigService"/>. Reads/writes a single JSON
/// document at <see cref="IConfigPathProvider.ConfigFilePath"/> using the
/// AOT-safe source-generated <see cref="FoundryConfigJsonContext"/>.
/// </summary>
public sealed class ConfigService : IConfigService
{
    private readonly IConfigPathProvider _paths;
    private readonly Action<string>? _onCorruptFile;
    private readonly object _gate = new();
    private FoundryConfig? _cachedConfig;

    /// <summary>
    /// Creates a service that persists to <paramref name="paths"/>.
    /// </summary>
    /// <param name="paths">Where the config file lives.</param>
    /// <param name="onCorruptFile">
    /// Optional callback invoked with a human-readable warning when the on-disk
    /// file is malformed. The service still returns defaults — it never throws
    /// from <see cref="Load"/> for parse failures, so <c>--help</c>/<c>--version</c>
    /// continue to work in the presence of a hand-edited bad config.
    /// </param>
    public ConfigService(IConfigPathProvider paths, Action<string>? onCorruptFile = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _onCorruptFile = onCorruptFile;
    }

    public FoundryConfig Load()
    {
        lock (_gate)
        {
            if (_cachedConfig is not null)
            {
                return _cachedConfig.Clone();
            }

            if (!File.Exists(_paths.ConfigFilePath))
            {
                _cachedConfig = new FoundryConfig();
                return _cachedConfig.Clone();
            }

            try
            {
                using var stream = File.OpenRead(_paths.ConfigFilePath);
                var loaded = JsonSerializer.Deserialize(stream, FoundryConfigJsonContext.Default.FoundryConfig)
                    ?? new FoundryConfig();
                _cachedConfig = loaded.Clone();
                return loaded.Clone();
            }
            catch (JsonException ex)
            {
                _onCorruptFile?.Invoke(
                    $"Config file at '{_paths.ConfigFilePath}' is malformed and will be reset to defaults: {ex.Message}");

                var defaults = new FoundryConfig();
                _cachedConfig = defaults.Clone();

                // Reset-on-disk is best-effort: Load() must not throw on parse failures
                // (commands like --help/--version need to keep working), so we swallow
                // any write-back errors after surfacing them through the warning callback.
                try
                {
                    Save(defaults);
                }
                catch (FoundryException writeEx)
                {
                    _onCorruptFile?.Invoke(
                        $"Config file at '{_paths.ConfigFilePath}' is malformed and defaults could not be written back: {writeEx.Message}");
                }

                return defaults.Clone();
            }
            catch (IOException ex)
            {
                // Surface I/O failures as classified errors rather than swallowing —
                // a corrupt file is recoverable, but a locked/unreadable file is not.
                throw new FoundryException(
                    ErrorCode.FileIoError,
                    $"Failed to read config file '{_paths.ConfigFilePath}': {ex.Message}",
                    hint: "Check file permissions or remove the file to reset to defaults.",
                    innerException: ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new PermissionException(
                    $"Permission denied reading config file '{_paths.ConfigFilePath}'.",
                    hint: "Check file permissions on the .foundry directory.",
                    innerException: ex);
            }
        }
    }

    public void Save(FoundryConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_paths.ConfigDirectory);
                using var stream = File.Create(_paths.ConfigFilePath);
                JsonSerializer.Serialize(stream, config, FoundryConfigJsonContext.Default.FoundryConfig);
                _cachedConfig = config.Clone();
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new PermissionException(
                    $"Permission denied writing config file '{_paths.ConfigFilePath}'.",
                    hint: "Check file permissions on the .foundry directory.",
                    innerException: ex);
            }
            catch (IOException ex)
            {
                throw new FoundryException(
                    ErrorCode.FileIoError,
                    $"Failed to write config file '{_paths.ConfigFilePath}': {ex.Message}",
                    hint: "Ensure the .foundry directory is writable and not full.",
                    innerException: ex);
            }
        }
    }

    public string? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var config = Load();
        return key switch
        {
            ConfigKeys.Port => config.ServerPort?.ToString(CultureInfo.InvariantCulture),
            ConfigKeys.CacheDirectory => config.CacheDirectory,
            ConfigKeys.IdleTimeoutMinutes => config.IdleTimeoutMinutes?.ToString(CultureInfo.InvariantCulture),
            ConfigKeys.LogLevel => config.LogLevel,
            _ => throw UnknownKey(key),
        };
    }

    public void Set(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);

        var config = Load();
        switch (key)
        {
            case ConfigKeys.Port:
                config.ServerPort = ConfigValueParser.ParsePort(value);
                break;
            case ConfigKeys.CacheDirectory:
                config.CacheDirectory = value;
                break;
            case ConfigKeys.IdleTimeoutMinutes:
                config.IdleTimeoutMinutes = ConfigValueParser.ParseIdleTimeoutMinutes(value);
                break;
            case ConfigKeys.LogLevel:
                config.LogLevel = ConfigValueParser.ParseLogLevel(value);
                break;
            default:
                throw UnknownKey(key);
        }
        Save(config);
    }

    public void Reset(string? key = null)
    {
        if (key is null)
        {
            Save(new FoundryConfig());
            return;
        }

        var config = Load();
        switch (key)
        {
            case ConfigKeys.Port:
                config.ServerPort = null;
                break;
            case ConfigKeys.CacheDirectory:
                config.CacheDirectory = null;
                break;
            case ConfigKeys.IdleTimeoutMinutes:
                config.IdleTimeoutMinutes = null;
                break;
            case ConfigKeys.LogLevel:
                config.LogLevel = null;
                break;
            default:
                throw UnknownKey(key);
        }
        Save(config);
    }

    private static FoundryException UnknownKey(string key) =>
        new(ErrorCode.InvalidArgument,
            $"Unknown config key '{key}'.",
            hint: $"Valid keys: {string.Join(", ", ConfigKeys.All)}.");
}
