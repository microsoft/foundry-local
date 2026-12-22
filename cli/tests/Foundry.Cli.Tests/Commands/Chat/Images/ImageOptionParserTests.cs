// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat.Images;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat.Images;

[Trait("Category", "Unit")]
public class ImageOptionParserTests
{
    [Fact]
    public void Resolve_NoPaths_ReturnsEmpty_AndDoesNotEnforceMultimodal()
    {
        var images = ImageOptionParser.ResolveAndValidate(
            Array.Empty<string>(),
            Detail(ModelType.Chat));

        Assert.Empty(images);
    }

    [Fact]
    public void Resolve_PathsOnNonMultimodalModel_ThrowsInvalidArgument()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\a.png", MinimalPng(8, 8));

        var ex = Assert.Throws<FoundryException>(() =>
            ImageOptionParser.ResolveAndValidate(
                new[] { @"C:\a.png" },
                Detail(ModelType.Chat),
                fs));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("multimodal", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Resolve_ValidPathsOnMultimodalModel_ReturnsAttachments()
    {
        var fs = new FakeImageFileSystem();
        var first = Path.Combine(Path.GetTempPath(), "a.png");
        var second = Path.Combine(Path.GetTempPath(), "b.png");
        fs.AddFile(first, MinimalPng(8, 8));
        fs.AddFile(second, MinimalPng(12, 16));

        var images = ImageOptionParser.ResolveAndValidate(
            new[] { first, second },
            Detail(ModelType.Multimodal),
            fs);

        Assert.Equal(2, images.Count);
        Assert.Equal("a.png", images[0].FileName);
        Assert.Equal("b.png", images[1].FileName);
    }

    [Fact]
    public void Resolve_InvalidPath_ThrowsInvalidArgument()
    {
        var fs = new FakeImageFileSystem();

        var ex = Assert.Throws<FoundryException>(() =>
            ImageOptionParser.ResolveAndValidate(
                new[] { @"C:\missing.png" },
                Detail(ModelType.Multimodal),
                fs));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    public void Resolve_TooManyImages_ThrowsInvalidArgument()
    {
        var fs = new FakeImageFileSystem();
        var paths = new string[ImageAttachmentValidator.MaxImages + 1];
        for (var i = 0; i < paths.Length; i++)
        {
            paths[i] = $@"C:\img{i}.png";
            fs.AddFile(paths[i], MinimalPng(8, 8));
        }

        var ex = Assert.Throws<FoundryException>(() =>
            ImageOptionParser.ResolveAndValidate(paths, Detail(ModelType.Multimodal), fs));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    private static ModelDetail Detail(ModelType type) => new()
    {
        Alias = "test",
        Id = "test-id",
        DisplayName = "test",
        Type = type,
        Device = DeviceKind.Cpu,
        FileSizeMb = 100,
        Cached = true,
    };

    private static byte[] MinimalPng(int width, int height)
    {
        var bytes = new byte[64];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        bytes[4] = 0x0D; bytes[5] = 0x0A; bytes[6] = 0x1A; bytes[7] = 0x0A;
        bytes[16] = (byte)((width >> 24) & 0xFF);
        bytes[17] = (byte)((width >> 16) & 0xFF);
        bytes[18] = (byte)((width >> 8) & 0xFF);
        bytes[19] = (byte)(width & 0xFF);
        bytes[20] = (byte)((height >> 24) & 0xFF);
        bytes[21] = (byte)((height >> 16) & 0xFF);
        bytes[22] = (byte)((height >> 8) & 0xFF);
        bytes[23] = (byte)(height & 0xFF);
        return bytes;
    }
}
