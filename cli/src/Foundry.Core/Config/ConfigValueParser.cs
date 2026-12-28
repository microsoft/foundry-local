// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Foundry.Core.Errors;

namespace Foundry.Core.Config;

/// <summary>
/// Parses and validates user-provided configuration values before they are persisted
/// or used as daemon spawn overrides.
/// </summary>
public static class ConfigValueParser
{
    public static readonly IReadOnlyList<string> LogLevelChoices = new[] { "debug", "info", "warn", "error" };

    public static int ParsePort(string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            || port < 0 || port > 65535)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Invalid port '{value}'. Port must be a number between 0 and 65535.",
                hint: "Use 0 for an OS-assigned ephemeral port, or a fixed value like 5273.");
        }

        return port;
    }

    public static int? ParseIdleTimeoutMinutes(string value)
    {
        if (string.Equals(value, "null", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "none", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "off", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            || minutes < 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Invalid idle timeout '{value}'. Idle timeout must be a non-negative integer or null.",
                hint: "Use '0', 'off', or 'null' to disable the idle timeout.");
        }

        return minutes;
    }

    public static string ParseLogLevel(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw InvalidLogLevel(value);
        }

        var normalized = value.Trim().ToLowerInvariant();
        if (!LogLevelChoices.Contains(normalized, StringComparer.Ordinal))
        {
            throw InvalidLogLevel(value);
        }

        return normalized;
    }

    private static FoundryException InvalidLogLevel(string? value) => new(
        ErrorCode.InvalidArgument,
        $"Invalid log level '{value}'. Log level must be one of debug, info, warn, or error.",
        hint: "Try 'info' or 'debug'.");
}
