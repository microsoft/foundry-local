// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Config;

/// <summary>
/// Applies the canonical settings precedence chain:
/// <list type="number">
///   <item>CLI flag (caller-supplied).</item>
///   <item><c>FOUNDRYLOCAL_*</c> environment variable.</item>
///   <item>Persisted config file (<see cref="IConfigService"/>).</item>
///   <item>Built-in default (e.g. <see cref="FoundryConfig.DefaultServerPort"/>).</item>
/// </list>
/// </summary>
/// <remarks>
/// Each <c>Resolve…</c> method takes the optional CLI override as its only
/// parameter; callers pass whatever <see cref="System.CommandLine"/> bound,
/// or <c>null</c> when the user didn't supply the flag. Returning a typed
/// value (e.g. <see cref="int"/> for port) means parsing happens once, here,
/// rather than at every call site.
/// </remarks>
public interface IConfigResolver
{
    /// <summary>Resolves the server port. Always returns a value (<see cref="FoundryConfig.DefaultServerPort"/> as last resort).</summary>
    int ResolveServerPort(int? cliOverride = null);

    /// <summary>Resolves only explicit server port sources. Returns <c>null</c> when no CLI, environment, or persisted value is set.</summary>
    int? ResolveServerPortOverride(int? cliOverride = null);

    /// <summary>Resolves the cache directory override. Returns <c>null</c> when none is set.</summary>
    string? ResolveCacheDirectory(string? cliOverride = null);

    /// <summary>Resolves the daemon idle timeout. Returns <c>null</c> when unset or explicitly disabled.</summary>
    TimeSpan? ResolveIdleTimeout(int? cliOverrideMinutes = null);

    /// <summary>Resolves daemon and SDK/Core logging verbosity. Always returns a canonical lower-case token.</summary>
    string ResolveLogLevel(string? cliOverride = null);

    /// <summary>True when colour output is disabled (<c>FOUNDRYLOCAL_NO_COLOR</c> set, any value).</summary>
    bool ResolveNoColor();

    /// <summary>True when colour output is forced on (<c>FOUNDRYLOCAL_FORCE_COLOR</c> set, any value).</summary>
    bool ResolveForceColor();
}

/// <summary>
/// Default <see cref="IConfigResolver"/>. Stateless aside from its dependencies;
/// safe to register as a DI singleton.
/// </summary>
public sealed class ConfigResolver : IConfigResolver
{
    private readonly IConfigService _config;
    private readonly IEnvironmentReader _env;

    public ConfigResolver(IConfigService config, IEnvironmentReader env)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(env);
        _config = config;
        _env = env;
    }

    public int ResolveServerPort(int? cliOverride = null)
        => ResolveServerPortOverride(cliOverride) ?? FoundryConfig.DefaultServerPort;

    public int? ResolveServerPortOverride(int? cliOverride = null)
    {
        if (cliOverride is int cli)
        {
            return cli;
        }

        var fromEnv = _env.Get(EnvironmentVariables.ServerPort);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return ConfigValueParser.ParsePort(fromEnv);
        }

        return LoadConfig().ServerPort;
    }

    public string? ResolveCacheDirectory(string? cliOverride = null) =>
        // No env-var override exists for the cache directory in spec 1.4.3 —
        // FOUNDRYLOCAL_HOME relocates the *.foundry directory itself, not the
        // model cache. Keep the chain as CLI → config → (no default).
        FirstNonEmpty(cliOverride, LoadConfig().CacheDirectory);

    public TimeSpan? ResolveIdleTimeout(int? cliOverrideMinutes = null)
    {
        if (cliOverrideMinutes is { } cli)
        {
            return cli <= 0 ? null : TimeSpan.FromMinutes(cli);
        }

        var configValue = LoadConfig().IdleTimeoutMinutes;
        return configValue > 0 ? TimeSpan.FromMinutes(configValue.Value) : null;
    }

    public string ResolveLogLevel(string? cliOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(cliOverride))
        {
            return ConfigValueParser.ParseLogLevel(cliOverride);
        }

        var configValue = LoadConfig().LogLevel;
        return string.IsNullOrWhiteSpace(configValue)
            ? FoundryConfig.DefaultLogLevel
            : ConfigValueParser.ParseLogLevel(configValue);
    }

    public bool ResolveNoColor() => _env.Get(EnvironmentVariables.NoColor) is not null;

    public bool ResolveForceColor() => _env.Get(EnvironmentVariables.ForceColor) is not null;

    private FoundryConfig LoadConfig() => _config.Load();

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
            {
                return c;
            }
        }
        return null;
    }
}
