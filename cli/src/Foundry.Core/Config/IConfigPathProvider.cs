// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Config;

/// <summary>
/// Resolves the location of the per-user <c>~/.foundry</c> directory and the
/// config file inside it. Honours <see cref="EnvironmentVariables.Home"/>.
/// </summary>
public interface IConfigPathProvider
{
    /// <summary>Absolute path to the <c>~/.foundry</c> directory (or <c>$FOUNDRYLOCAL_HOME</c>).</summary>
    string ConfigDirectory { get; }

    /// <summary>Absolute path to <c>config.json</c> inside <see cref="ConfigDirectory"/>.</summary>
    string ConfigFilePath { get; }
}

/// <summary>
/// Default <see cref="IConfigPathProvider"/>: <c>$FOUNDRYLOCAL_HOME</c> if set,
/// otherwise <c>$HOME/.foundry</c> (cross-platform via
/// <see cref="Environment.SpecialFolder.UserProfile"/>).
/// </summary>
public sealed class DefaultConfigPathProvider : IConfigPathProvider
{
    public const string ConfigFileName = "config.json";
    public const string DefaultDirectoryName = ".foundry";

    public DefaultConfigPathProvider(IEnvironmentReader environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        var home = environment.Get(EnvironmentVariables.Home);
        if (string.IsNullOrWhiteSpace(home))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            home = Path.Combine(userProfile, DefaultDirectoryName);
        }

        ConfigDirectory = home;
        ConfigFilePath = Path.Combine(home, ConfigFileName);
    }

    public string ConfigDirectory { get; }
    public string ConfigFilePath { get; }
}
