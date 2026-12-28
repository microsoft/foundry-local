// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;

namespace Foundry.Cli.Commands.Cache;

internal static class CacheDirectoryService
{
    public static string GetEffectiveCacheDirectory(IConfigService config, IConfigPathProvider paths)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(paths);

        var configured = config.Load().CacheDirectory;
        return string.IsNullOrWhiteSpace(configured)
            ? GetDefaultCacheDirectory(paths)
            : configured;
    }

    public static bool IsUserSet(IConfigService config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return !string.IsNullOrWhiteSpace(config.Load().CacheDirectory);
    }

    public static string GetDefaultCacheDirectory(IConfigPathProvider paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Path.Combine(paths.ConfigDirectory, "cache", "models");
    }

    public static async Task ApplyChangeAsync(
        IConfigService config,
        IServerService server,
        IConfigPathProvider paths,
        IPromptService prompts,
        IOutputRenderer renderer,
        OutputMode outputMode,
        string newPath,
        bool force,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(renderer);

        var fullPath = ValidateExistingWritableDirectory(newPath);
        var previousPath = GetEffectiveCacheDirectory(config, paths);
        var requiresRestart = !PathsEqual(previousPath, fullPath);

        if (requiresRestart && !force && outputMode != OutputMode.Json)
        {
            renderer.RenderWarning("Changing the model cache directory requires restarting the Foundry daemon.");
            var confirmed = await prompts.ConfirmAsync(
                "Stop the daemon now so the cache change takes effect on the next command?",
                cancellationToken).ConfigureAwait(false);
            if (!confirmed)
            {
                throw new FoundryException(
                    ErrorCode.Cancelled,
                    "Cache directory change cancelled.");
            }
        }

        if (requiresRestart)
        {
            await server.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        config.Set(ConfigKeys.CacheDirectory, fullPath);
    }

    public static string ValidateExistingWritableDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Cache directory path cannot be empty.",
                hint: "Pass an existing writable directory.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Invalid cache directory path '{path}'.",
                hint: "Pass an existing writable directory path.",
                innerException: ex);
        }

        if (!Directory.Exists(fullPath))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Cache directory '{fullPath}' does not exist.",
                hint: "Create the directory first, then retry.");
        }

        var probe = Path.Combine(fullPath, $".foundry-write-test-{Guid.NewGuid():N}.tmp");
        try
        {
            using (File.Create(probe, bufferSize: 1, FileOptions.DeleteOnClose))
            {
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PermissionException(
                $"Cache directory '{fullPath}' is not writable.",
                hint: "Choose a directory your user account can write to.",
                innerException: ex);
        }
        catch (IOException ex)
        {
            throw new FoundryException(
                ErrorCode.FileIoError,
                $"Cache directory '{fullPath}' is not writable: {ex.Message}",
                hint: "Choose another directory or free disk space.",
                innerException: ex);
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }
            catch (IOException)
            {
            }
        }
        return fullPath;
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
