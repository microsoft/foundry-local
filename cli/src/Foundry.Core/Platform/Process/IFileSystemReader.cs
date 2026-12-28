// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform.Process;

/// <summary>
/// Test seam over read-only file-system access used by Linux platform code
/// (which derives CPU info from <c>/proc/cpuinfo</c>).
/// </summary>
internal interface IFileSystemReader
{
    /// <summary>
    /// Reads <paramref name="path"/> in full as text, returning <c>null</c> if the
    /// file does not exist or is unreadable.
    /// </summary>
    string? TryReadAllText(string path);
}

/// <summary>Production <see cref="IFileSystemReader"/> backed by <see cref="File"/>.</summary>
internal sealed class DefaultFileSystemReader : IFileSystemReader
{
    public string? TryReadAllText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return null; }
    }
}
