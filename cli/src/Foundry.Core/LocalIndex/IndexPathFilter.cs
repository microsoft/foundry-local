// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.RegularExpressions;
using Foundry.Core.Errors;

namespace Foundry.Core.LocalIndex;

internal sealed class IndexPathFilter
{
    private readonly Regex[] _include;
    private readonly Regex[] _exclude;
    private readonly Regex[] _excludedSubtrees;

    internal IndexPathFilter(IReadOnlyList<string>? include, IReadOnlyList<string>? exclude)
    {
        _include = Compile(include);
        _exclude = Compile(exclude);
        _excludedSubtrees = Compile(exclude?.Where(pattern =>
            pattern == "**" || pattern.Replace('\\', '/').EndsWith("/**", StringComparison.Ordinal)).ToArray());
    }

    internal bool Matches(string path)
    {
        var normalized = path.Replace('\\', '/');
        return (_include.Length == 0 || _include.Any(pattern => pattern.IsMatch(normalized))) &&
            !_exclude.Any(pattern => pattern.IsMatch(normalized));
    }

    internal bool ExcludesSubtree(string path) =>
        _excludedSubtrees.Any(pattern => pattern.IsMatch(path.Replace('\\', '/') + "/"));

    internal static string? NormalizeSearchPath(string? path)
    {
        if (path is null)
        {
            return null;
        }
        if (path == ".")
        {
            return "";
        }
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        Validate(normalized);
        if (normalized.IndexOfAny(['*', '?']) >= 0)
        {
            throw Invalid();
        }
        return normalized;
    }

    internal static bool InSubtree(string path, string? prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return true;
        }
        var normalized = path.Replace('\\', '/');
        return normalized == prefix || normalized.StartsWith(prefix + "/", StringComparison.Ordinal);
    }

    private static Regex[] Compile(IReadOnlyList<string>? patterns)
    {
        if (patterns is null)
        {
            return [];
        }
        if (patterns.Count > 32)
        {
            throw Invalid();
        }
        return patterns.Select(pattern =>
        {
            Validate(pattern);
            var normalized = pattern.Replace('\\', '/');
            var expression = new StringBuilder("^");
            if (!normalized.Contains('/'))
            {
                expression.Append("(?:.*/)?");
            }
            for (var i = 0; i < normalized.Length; i++)
            {
                var character = normalized[i];
                if (character == '*' && i + 1 < normalized.Length && normalized[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < normalized.Length && normalized[i + 1] == '/')
                    {
                        expression.Append("(?:.*/)?");
                        i++;
                    }
                    else
                    {
                        expression.Append(".*");
                    }
                }
                else
                {
                    expression.Append(character switch
                    {
                        '*' => "[^/]*",
                        '?' => "[^/]",
                        _ => Regex.Escape(character.ToString()),
                    });
                }
            }
            expression.Append('$');
            try
            {
                return new Regex(expression.ToString(),
                    RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking);
            }
            catch (NotSupportedException)
            {
                throw new FoundryException(ErrorCode.InvalidArgument, "The source glob is too complex.", "Use a shorter glob with fewer wildcards.");
            }
        }).ToArray();
    }

    private static void Validate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 512 ||
            path.IndexOfAny(['\0', ':']) >= 0 || Path.IsPathRooted(path) ||
            path.Replace('\\', '/').Split('/').Any(part => part is "" or "." or ".."))
        {
            throw Invalid();
        }
    }

    private static FoundryException Invalid() => new(ErrorCode.InvalidArgument,
        "Use relative paths or globs without empty, '.' or '..' segments (up to 32 patterns, 512 characters each).");
}
