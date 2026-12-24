// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Cli;

/// <summary>
/// Single source of truth for the public GitHub repository identity the CLI
/// references at runtime (currently only the <c>foundry report</c> command's
/// "open a new issue" URL). Centralizing this means a future repository move
/// is a one-line change rather than a hunt for hardcoded URLs.
/// </summary>
internal static class RepositoryInfo
{
    /// <summary>GitHub <c>owner/name</c> slug for the public repository.</summary>
    internal const string Slug = "microsoft/Foundry-Local";

    /// <summary>Public repository URL (no trailing slash).</summary>
    internal const string Url = "https://github.com/" + Slug;

    /// <summary>URL that opens the new-issue form on the public repository.</summary>
    internal const string NewIssueUrl = Url + "/issues/new";
}
