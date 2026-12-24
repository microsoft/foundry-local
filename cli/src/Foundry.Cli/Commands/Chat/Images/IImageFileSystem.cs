// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Images;

/// <summary>
/// File-system surface used by <see cref="ImageAttachmentValidator"/>.
/// Production composition uses <see cref="DefaultImageFileSystem"/>; tests
/// inject a fake so validation can be exercised without touching disk.
/// </summary>
public interface IImageFileSystem
{
    bool FileExists(string path);
    bool IsDirectory(string path);
    long GetLength(string path);
    byte[] ReadAllBytes(string path);
}

internal sealed class DefaultImageFileSystem : IImageFileSystem
{
    public static readonly DefaultImageFileSystem Instance = new();

    public bool FileExists(string path) => File.Exists(path);
    public bool IsDirectory(string path) => Directory.Exists(path);
    public long GetLength(string path) => new FileInfo(path).Length;
    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);
}
