// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Spectre.Console;

namespace Foundry.Cli.Output;

internal static class WebServiceUrls
{
    public static IEnumerable<(string Label, string Url)> GetApiUrls(IReadOnlyList<string> webUrls)
    {
        foreach (var webUrl in webUrls)
        {
            var root = webUrl.TrimEnd('/');
            yield return ("Public Catalog API", $"{root}/v1/");
            yield return ("Local Catalog (BYOM) API", $"{root}/catalogs/local/v1/");
        }
    }

    public static void RenderApiUrls(IAnsiConsole console, IReadOnlyList<string> webUrls)
    {
        foreach (var (label, url) in GetApiUrls(webUrls))
        {
            console.MarkupLineInterpolated($"  [grey]{label}: {url}[/]");
        }
    }
}
