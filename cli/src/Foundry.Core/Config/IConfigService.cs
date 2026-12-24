// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Config;

/// <summary>
/// File-backed user configuration. Backing store is a single JSON document
/// (default: <c>~/.foundry/config.json</c>) that contains only the keys the
/// user has explicitly set. Unset keys fall through to env-var/default
/// resolution via <see cref="IConfigResolver"/>.
/// </summary>
/// <remarks>
/// <para>
/// All <c>Get</c>/<c>Set</c>/<c>Reset</c> calls operate on the canonical
/// string key names defined in <see cref="ConfigKeys"/>. Unknown keys throw
/// <see cref="Errors.FoundryException"/> with <see cref="Errors.ErrorCode.InvalidArgument"/>.
/// </para>
/// <para>
/// Implementations must be tolerant of:
/// <list type="bullet">
///   <item>Missing config file → returns an empty <see cref="FoundryConfig"/>.</item>
///   <item>Corrupt config file → emits a warning callback (if provided) and returns defaults
///         without throwing, so commands like <c>--help</c>/<c>--version</c> still succeed.</item>
///   <item>Missing keys in an otherwise-valid file → <see cref="Get"/> returns <c>null</c>.</item>
/// </list>
/// </para>
/// </remarks>
public interface IConfigService
{
    /// <summary>Loads the persisted config from disk. Returns an empty (defaults) object when no file exists.</summary>
    FoundryConfig Load();

    /// <summary>Persists <paramref name="config"/> to disk, creating the parent directory if needed.</summary>
    void Save(FoundryConfig config);

    /// <summary>
    /// Returns the user-set string value for <paramref name="key"/>, or <c>null</c> when unset.
    /// Numeric values (e.g. port) are stringified using invariant culture.
    /// </summary>
    string? Get(string key);

    /// <summary>
    /// Persists a single key. Validates that <paramref name="key"/> is recognised and that
    /// <paramref name="value"/> parses for typed keys (e.g. port must be a TCP port number).
    /// </summary>
    void Set(string key, string value);

    /// <summary>
    /// Clears one key (when <paramref name="key"/> is supplied) or every key (when <c>null</c>).
    /// Saves the resulting config to disk.
    /// </summary>
    void Reset(string? key = null);
}
