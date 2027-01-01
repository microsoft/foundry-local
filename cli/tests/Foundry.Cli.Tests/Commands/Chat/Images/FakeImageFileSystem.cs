// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat.Images;

namespace Foundry.Cli.Tests.Commands.Chat.Images;

internal sealed class FakeImageFileSystem : IImageFileSystem
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _lengths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Exception> _readErrors = new(StringComparer.OrdinalIgnoreCase);

    public void AddFile(string path, byte[] bytes)
    {
        _files[path] = bytes;
        _lengths[path] = bytes.LongLength;
    }

    public void AddFileLength(string path, long length)
    {
        // Useful for the oversized-pre-read case where we want to assert the
        // validator never calls ReadAllBytes on a too-large file.
        _lengths[path] = length;
        _files[path] = Array.Empty<byte>();
    }

    public void AddDirectory(string path) => _directories.Add(path);

    public void SetReadError(string path, Exception ex) => _readErrors[path] = ex;

    public bool FileExists(string path) => _files.ContainsKey(path) || _lengths.ContainsKey(path);

    public bool IsDirectory(string path) => _directories.Contains(path);

    public long GetLength(string path) =>
        _lengths.TryGetValue(path, out var len) ? len : throw new FileNotFoundException(path);

    public byte[] ReadAllBytes(string path)
    {
        if (_readErrors.TryGetValue(path, out var ex))
        {
            throw ex;
        }
        return _files.TryGetValue(path, out var bytes) ? bytes : throw new FileNotFoundException(path);
    }
}
