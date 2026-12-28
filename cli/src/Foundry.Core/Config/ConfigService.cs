// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Foundry.Core.Errors;
using Microsoft.Win32.SafeHandles;

namespace Foundry.Core.Config;

/// <summary>
/// File-backed <see cref="IConfigService"/>. Reads/writes a single JSON
/// document at <see cref="IConfigPathProvider.ConfigFilePath"/> using the
/// AOT-safe source-generated <see cref="FoundryConfigJsonContext"/>.
/// </summary>
public sealed partial class ConfigService : IConfigService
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
            catch (JsonException)
            {
                _onCorruptFile?.Invoke(
                    $"Config file at '{_paths.ConfigFilePath}' is malformed. Using defaults without modifying the file.");
                _cachedConfig = new FoundryConfig();
                return _cachedConfig.Clone();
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
            var path = _paths.ConfigFilePath;
            string? temporary = null;
            try
            {
                Directory.CreateDirectory(_paths.ConfigDirectory);
                var file = new FileInfo(path);
                var sidecarPrefix = path;
                if (file.LinkTarget is not null)
                {
                    path = OperatingSystem.IsWindows()
                        ? ResolveWindowsTarget(file.FullName)
                        : ResolveUnixTarget(file.FullName);
                    if (Directory.Exists(path))
                    {
                        throw new IOException("The config link must target a file, not a directory.");
                    }
                    sidecarPrefix = Path.Combine(Path.GetDirectoryName(path)!, file.Name);
                }

                temporary = $"{sidecarPrefix}.{Guid.NewGuid():N}.tmp";
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                using (var stream = new FileStream(temporary, options))
                {
                    JsonSerializer.Serialize(stream, config, FoundryConfigJsonContext.Default.FoundryConfig);
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(path))
                {
                    var backup = IsMalformed(path) ? $"{sidecarPrefix}.{Guid.NewGuid():N}.bad" : null;
                    File.Replace(temporary, path, backup);
                    if (backup is not null)
                    {
                        _onCorruptFile?.Invoke($"Preserved the malformed config file at '{backup}'.");
                    }
                }
                else
                {
                    File.Move(temporary, path);
                }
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
            finally
            {
                try { if (temporary is not null) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static unsafe string ResolveWindowsTarget(string path)
    {
        // Resolve the opened file, not a lexical link walk, and retain the extended UNC prefix.
        using var handle = File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete);
        var buffer = new char[512];
        while (true)
        {
            uint length;
            fixed (char* name = buffer)
            {
                length = GetFinalPathNameByHandle(handle, name, (uint)buffer.Length, 0);
            }
            if (length == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 5)
                {
                    throw new UnauthorizedAccessException("Access denied resolving the config link target.");
                }
                throw new IOException($"Could not resolve the config link target (Windows error {error}).");
            }
            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }
            buffer = new char[checked((int)length + 1)];
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(
        SafeFileHandle handle, char* path, uint pathLength, uint flags);

    private static string ResolveUnixTarget(string path)
    {
        var pending = new Stack<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse());
        var resolved = "/";
        var links = 0;
        // Follow each link before interpreting '..' in its target.
        while (pending.TryPop(out var part))
        {
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? "/";
                continue;
            }

            var candidate = Path.Combine(resolved, part);
            var target = new FileInfo(candidate).LinkTarget;
            if (target is null)
            {
                if (pending.Count > 0 && !Directory.Exists(candidate))
                {
                    throw new DirectoryNotFoundException($"Config path directory '{candidate}' was not found.");
                }
                resolved = candidate;
                continue;
            }
            if (++links > 40)
            {
                throw new IOException("Too many symbolic links in the config path.");
            }

            if (Path.IsPathRooted(target))
            {
                resolved = "/";
            }
            // A trailing slash requires the target to be a directory, just like '/.'.
            if (target.EndsWith('/'))
            {
                pending.Push(".");
            }
            foreach (var component in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                pending.Push(component);
            }
        }
        return resolved;
    }

    private static bool IsMalformed(string path)
    {
        using var stream = File.OpenRead(path);
        try
        {
            JsonSerializer.Deserialize(stream, FoundryConfigJsonContext.Default.FoundryConfig);
            return false;
        }
        catch (JsonException)
        {
            return true;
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
