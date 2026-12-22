// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Services;

using System.Reflection;

public sealed class VersionService : IVersionService
{
    private readonly Assembly _assembly;

    public VersionService(Assembly assembly)
    {
        _assembly = assembly;
    }

    public string GetVersion()
    {
        var informationalVersion = _assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(informationalVersion))
            return informationalVersion;

        var version = _assembly.GetName().Version;

        if (version is null)
            return "0.0.0";

        var patch = version.Build >= 0 ? version.Build : 0;
        return $"{version.Major}.{version.Minor}.{patch}";
    }
}
