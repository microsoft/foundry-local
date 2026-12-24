// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using Foundry.Cli.Commands.Cache;
using Foundry.Core.Config;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Config;

internal static class ConfigCommandTree
{
    public static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var command = new Command("config", "View and edit persistent Foundry CLI settings");
        command.SetAction(parseResult =>
        {
            var outputMode = parseResult.GetValue(Program.OutputOption);
            using var sp = serviceFactory(outputMode);
            sp.GetRequiredService<IOutputRenderer>().RenderInfo("Use 'foundry config --help' to see configuration commands.");
            return 0;
        });
        command.Add(BuildShowCommand(serviceFactory));
        command.Add(BuildSetCommand(serviceFactory));
        command.Add(BuildResetCommand(serviceFactory));
        return command;
    }

    private static Command BuildShowCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("show", "Show all configuration values and their sources");
        command.SetAction(parseResult =>
        {
            var outputMode = parseResult.GetValue(Program.OutputOption);
            using var sp = serviceFactory(outputMode);
            var rows = BuildRows(
                sp.GetRequiredService<IConfigService>(),
                sp.GetRequiredService<IConfigPathProvider>());
            var renderer = sp.GetRequiredService<IOutputRenderer>();

            if (outputMode == OutputMode.Json)
            {
                renderer.RenderJson(new ConfigShowResponse { Settings = rows }, ConfigCommandsJsonContext.Default.ConfigShowResponse);
            }
            else
            {
                renderer.RenderTable(rows, Columns);
            }
            return 0;
        });
        return command;
    }

    internal static IReadOnlyList<ConfigSettingDto> BuildRows(IConfigService configService, IConfigPathProvider paths)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(paths);

        var config = configService.Load();
        return new[]
        {
            Row(ConfigKeys.Port, config.ServerPort?.ToString(CultureInfo.InvariantCulture), "auto", userSet: config.ServerPort is not null),
            Row(ConfigKeys.CacheDirectory, config.CacheDirectory, CacheDirectoryService.GetDefaultCacheDirectory(paths), userSet: config.CacheDirectory is not null),
            Row(
                ConfigKeys.IdleTimeoutMinutes,
                config.IdleTimeoutMinutes == 0 ? "disabled" : config.IdleTimeoutMinutes?.ToString(CultureInfo.InvariantCulture),
                "disabled",
                userSet: config.IdleTimeoutMinutes is not null),
            Row(ConfigKeys.LogLevel, config.LogLevel, FoundryConfig.DefaultLogLevel, userSet: config.LogLevel is not null),
        };
    }

    private static ConfigSettingDto Row(string key, string? configured, string? fallback, bool userSet) => new()
    {
        Key = key,
        Value = string.IsNullOrWhiteSpace(configured) ? (fallback ?? "—") : configured,
        UserSet = userSet,
    };

    private static readonly IReadOnlyList<TableColumn<ConfigSettingDto>> Columns = new[]
    {
        new TableColumn<ConfigSettingDto>("Key", r => r.Key),
        new TableColumn<ConfigSettingDto>("Value", r => r.Value),
        new TableColumn<ConfigSettingDto>("Source", r => r.UserSet ? "user" : "default"),
    };

    private static Command BuildSetCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("set", "Persist a configuration value");
        var keyArgument = new Argument<string>("key")
        {
            Description = $"Configuration key ({string.Join("|", ConfigKeys.All)}).",
        };
        var valueArgument = new Argument<string>("value")
        {
            Description = "Value to persist.",
        };
        var forceOption = new Option<bool>("--force", "-f")
        {
            Description = "Apply daemon-affecting changes without an interactive restart confirmation.",
        };
        command.Add(keyArgument);
        command.Add(valueArgument);
        command.Add(forceOption);
        command.SetAction((parseResult, ct) => RunSetAsync(parseResult, serviceFactory, keyArgument, valueArgument, forceOption, ct));
        return command;
    }

    private static async Task<int> RunSetAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string> keyArgument,
        Argument<string> valueArgument,
        Option<bool> forceOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var key = NormalizeKey(parseResult.GetValue(keyArgument));
        var value = parseResult.GetValue(valueArgument)
            ?? throw new FoundryException(ErrorCode.InvalidArgument, "Config value is required.");
        var force = parseResult.GetValue(forceOption);

        await using var sp = serviceFactory(outputMode);
        var config = sp.GetRequiredService<IConfigService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        if (key == ConfigKeys.CacheDirectory)
        {
            await CacheDirectoryService.ApplyChangeAsync(
                config,
                sp.GetRequiredService<IServerService>(),
                sp.GetRequiredService<IConfigPathProvider>(),
                sp.GetRequiredService<IPromptService>(),
                renderer,
                outputMode,
                value,
                force,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (RequiresDaemonRestart(key) && ValueWillChange(config, key, value))
            {
                ValidateDaemonRestartValue(key, value);
                await ConfirmDaemonRestartAsync(
                    sp.GetRequiredService<IServerService>(),
                    sp.GetRequiredService<IPromptService>(),
                    renderer,
                    outputMode,
                    force,
                    $"Changing '{key}' requires restarting the Foundry daemon.",
                    cancellationToken).ConfigureAwait(false);
            }
            config.Set(key, value);
        }

        RenderMutation(renderer, outputMode, $"Set {key}.", ConfigCommandsJsonContext.Default.ConfigMutationResponse);
        return 0;
    }

    private static Command BuildResetCommand(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        var command = new Command("reset", "Reset one configuration key, or all keys");
        var keyArgument = new Argument<string?>("key")
        {
            Arity = ArgumentArity.ZeroOrOne,
            Description = "Configuration key to reset. Omit to reset all keys.",
        };
        var forceOption = new Option<bool>("--force", "-f")
        {
            Description = "Reset without confirmation.",
        };
        command.Add(keyArgument);
        command.Add(forceOption);
        command.SetAction((parseResult, ct) => RunResetAsync(parseResult, serviceFactory, keyArgument, forceOption, ct));
        return command;
    }

    private static async Task<int> RunResetAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string?> keyArgument,
        Option<bool> forceOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var rawKey = parseResult.GetValue(keyArgument);
        var key = rawKey is null ? null : NormalizeKey(rawKey);
        var force = parseResult.GetValue(forceOption);

        if (outputMode == OutputMode.Json && key is null && !force)
        {
            throw new FoundryException(ErrorCode.InvalidArgument, "Resetting all configuration values in JSON mode requires --force.");
        }

        await using var sp = serviceFactory(outputMode);
        var config = sp.GetRequiredService<IConfigService>();
        var prompts = sp.GetRequiredService<IPromptService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();

        if (!force && outputMode != OutputMode.Json)
        {
            var target = key is null ? "all configuration values" : $"'{key}'";
            var confirmed = await prompts.ConfirmAsync($"Reset {target}?", cancellationToken).ConfigureAwait(false);
            if (!confirmed)
            {
                throw new FoundryException(ErrorCode.Cancelled, "Config reset cancelled.");
            }
        }

        var shouldStopDaemon = key is null
            ? RestartKeys.Any(k => config.Get(k) is not null)
            : RequiresDaemonRestart(key) && config.Get(key) is not null;
        if (shouldStopDaemon)
        {
            await sp.GetRequiredService<IServerService>().StopAsync(cancellationToken).ConfigureAwait(false);
        }

        config.Reset(key);

        var message = key is null ? "Reset all configuration values." : $"Reset {key}.";
        RenderMutation(renderer, outputMode, message, ConfigCommandsJsonContext.Default.ConfigMutationResponse);
        return 0;
    }

    private static string NormalizeKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Config key is required.",
                hint: $"Valid keys: {string.Join(", ", ConfigKeys.All)}.");
        }

        var normalized = key.Trim().ToLowerInvariant();
        if (!ConfigKeys.All.Contains(normalized, StringComparer.Ordinal))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Unknown config key '{key}'.",
                hint: $"Valid keys: {string.Join(", ", ConfigKeys.All)}.");
        }
        return normalized;
    }

    private static readonly IReadOnlyList<string> RestartKeys = new[]
    {
        ConfigKeys.Port,
        ConfigKeys.CacheDirectory,
        ConfigKeys.IdleTimeoutMinutes,
        ConfigKeys.LogLevel,
    };

    private static bool RequiresDaemonRestart(string key) =>
        RestartKeys.Contains(key, StringComparer.Ordinal);

    private static bool ValueWillChange(IConfigService config, string key, string value)
    {
        var current = config.Get(key);
        if (key == ConfigKeys.IdleTimeoutMinutes
            && (string.Equals(value, "0", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "null", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "none", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "off", StringComparison.OrdinalIgnoreCase)))
        {
            return current is not null;
        }
        if (key == ConfigKeys.LogLevel)
        {
            return !string.Equals(current, ConfigValueParser.ParseLogLevel(value), StringComparison.Ordinal);
        }
        return !string.Equals(current, value, StringComparison.Ordinal);
    }

    private static void ValidateDaemonRestartValue(string key, string value)
    {
        if (key == ConfigKeys.Port)
        {
            _ = ConfigValueParser.ParsePort(value);
        }
        else if (key == ConfigKeys.IdleTimeoutMinutes)
        {
            _ = ConfigValueParser.ParseIdleTimeoutMinutes(value);
        }
        else if (key == ConfigKeys.LogLevel)
        {
            _ = ConfigValueParser.ParseLogLevel(value);
        }
    }

    private static async Task ConfirmDaemonRestartAsync(
        IServerService server,
        IPromptService prompts,
        IOutputRenderer renderer,
        OutputMode outputMode,
        bool force,
        string warning,
        CancellationToken cancellationToken)
    {
        if (!force && outputMode != OutputMode.Json)
        {
            renderer.RenderWarning(warning);
            var confirmed = await prompts.ConfirmAsync(
                "Stop the daemon now so the change takes effect on the next command?",
                cancellationToken).ConfigureAwait(false);
            if (!confirmed)
            {
                throw new FoundryException(ErrorCode.Cancelled, "Config change cancelled.");
            }
        }

        await server.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void RenderMutation(
        IOutputRenderer renderer,
        OutputMode outputMode,
        string message,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<ConfigMutationResponse> jsonTypeInfo)
    {
        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(new ConfigMutationResponse { Success = true, Message = message }, jsonTypeInfo);
        }
        else
        {
            renderer.RenderSuccess(message);
        }
    }
}
