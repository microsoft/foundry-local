// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Core.Errors;

namespace Foundry.Cli.Tests.Commands.Chat.Images;

[Trait("Category", "Unit")]
public class ImageAttachmentValidatorTests
{
    [Fact]
    public void Validate_EmptyPath_Throws()
    {
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(string.Empty, new FakeImageFileSystem()));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    public void Validate_MissingFile_Throws()
    {
        var fs = new FakeImageFileSystem();
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\missing.png", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("not found", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_DirectoryPath_Throws()
    {
        var fs = new FakeImageFileSystem();
        fs.AddDirectory(@"C:\images");
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\images", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("directory", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_UnreadableFile_Throws()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\a.png", MakeValidPng(16, 16));
        fs.SetReadError(@"C:\a.png", new UnauthorizedAccessException("denied"));
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\a.png", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("read", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_OversizedPerImage_Throws()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFileLength(@"C:\big.png", ImageAttachmentValidator.MaxPerImageBytes + 1L);
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\big.png", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("15 MB", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_EmptyFile_Throws()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\empty.png", Array.Empty<byte>());
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\empty.png", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("image", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_UnknownMagicBytes_Throws()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\junk.png", new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09 });
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\junk.png", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("image", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_ExtensionMagicMismatch_Throws()
    {
        var fs = new FakeImageFileSystem();
        // .png file but contents are JPEG bytes.
        fs.AddFile(@"C:\a.png", MakeValidJpeg(32, 32));
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\a.png", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("extension", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_PngWithExcessiveDimensions_Throws()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\huge.png", MakeValidPng(9000, 100));
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\huge.png", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("8192", ex.Message);
    }

    [Fact]
    public void Validate_PngZeroDimension_Throws()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\zero.png", MakeValidPng(0, 100));
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\zero.png", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    public void Validate_ValidPng_Succeeds()
    {
        var fs = new FakeImageFileSystem();
        var bytes = MakeValidPng(640, 480);
        var path = Path.Combine(Path.GetTempPath(), "good.png");
        fs.AddFile(path, bytes);
        var att = ImageAttachmentValidator.Validate(path, fs);
        Assert.Equal("image/png", att.MimeType);
        Assert.Equal(640, att.WidthPx);
        Assert.Equal(480, att.HeightPx);
        Assert.Equal("good.png", att.FileName);
        Assert.Equal(bytes.Length, att.Bytes.Length);
    }

    [Fact]
    public void Validate_ValidJpeg_Succeeds()
    {
        var fs = new FakeImageFileSystem();
        var bytes = MakeValidJpeg(800, 600);
        fs.AddFile(@"C:\good.jpg", bytes);
        var att = ImageAttachmentValidator.Validate(@"C:\good.jpg", fs);
        Assert.Equal("image/jpeg", att.MimeType);
        Assert.Equal(800, att.WidthPx);
        Assert.Equal(600, att.HeightPx);
    }

    [Fact]
    public void Validate_ValidJpegWithJpegExtension_Succeeds()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\good.jpeg", MakeValidJpeg(100, 50));
        var att = ImageAttachmentValidator.Validate(@"C:\good.jpeg", fs);
        Assert.Equal("image/jpeg", att.MimeType);
    }

    [Fact]
    public void Validate_ValidWebpVp8x_Succeeds()
    {
        var fs = new FakeImageFileSystem();
        var bytes = MakeValidWebpVp8x(1024, 768);
        fs.AddFile(@"C:\good.webp", bytes);
        var att = ImageAttachmentValidator.Validate(@"C:\good.webp", fs);
        Assert.Equal("image/webp", att.MimeType);
        Assert.Equal(1024, att.WidthPx);
        Assert.Equal(768, att.HeightPx);
    }

    [Fact]
    public void Validate_ValidWebpVp8Lossy_SucceedsWithoutDimensions()
    {
        var fs = new FakeImageFileSystem();
        // VP8 lossy WEBP: dimensions are not parsed here; we accept it.
        fs.AddFile(@"C:\good.webp", MakeMinimalWebp("VP8 "));
        var att = ImageAttachmentValidator.Validate(@"C:\good.webp", fs);
        Assert.Equal("image/webp", att.MimeType);
        Assert.Equal(0, att.WidthPx);
        Assert.Equal(0, att.HeightPx);
    }

    [Fact]
    public void Validate_QuotedWindowsPath_IsStripped()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\good.png", MakeValidPng(8, 8));
        var att = ImageAttachmentValidator.Validate("\"C:\\good.png\"", fs);
        Assert.Equal(@"C:\good.png", att.Path);
    }

    [Fact]
    public void Validate_WebpVp8xExcessiveDimensions_Throws()
    {
        var fs = new FakeImageFileSystem();
        fs.AddFile(@"C:\huge.webp", MakeValidWebpVp8x(9000, 100));
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.Validate(@"C:\huge.webp", fs));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("8192", ex.Message);
    }

    [Fact]
    public void ValidateRequestLimits_TooManyImages_Throws()
    {
        var atts = Enumerable.Range(0, ImageAttachmentValidator.MaxImages + 1)
            .Select(i => MakeAttachment(8, 8, 1024))
            .ToList();
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.ValidateRequestLimits(atts));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("6", ex.Message);
    }

    [Fact]
    public void ValidateRequestLimits_OverTotalBytes_Throws()
    {
        var atts = Enumerable.Range(0, 4)
            .Select(_ => MakeAttachment(8, 8, 11 * 1024 * 1024))
            .ToList();
        var ex = Assert.Throws<FoundryException>(() =>
            ImageAttachmentValidator.ValidateRequestLimits(atts));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("40 MB", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateRequestLimits_WithinLimits_DoesNotThrow()
    {
        var atts = new List<ImageAttachment>
        {
            MakeAttachment(8, 8, 100 * 1024),
            MakeAttachment(8, 8, 200 * 1024),
        };
        ImageAttachmentValidator.ValidateRequestLimits(atts);
    }

    private static ImageAttachment MakeAttachment(int w, int h, int bytes) =>
        new(@"C:\x.png", "x.png", "image/png", w, h, new byte[bytes]);

    // --- Fake image byte builders -------------------------------------

    private static byte[] MakeValidPng(int width, int height)
    {
        // PNG signature (8) + IHDR length (4) + "IHDR" (4) + width (4) + height (4)
        // + bit depth (1) + color type (1) + compression (1) + filter (1) +
        // interlace (1) + CRC (4) = 33 bytes minimum.
        var bytes = new byte[33];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        bytes[4] = 0x0D; bytes[5] = 0x0A; bytes[6] = 0x1A; bytes[7] = 0x0A;
        // IHDR chunk length = 13
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 13u);
        bytes[12] = (byte)'I'; bytes[13] = (byte)'H'; bytes[14] = (byte)'D'; bytes[15] = (byte)'R';
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), (uint)height);
        bytes[24] = 8;  // bit depth
        bytes[25] = 2;  // color type (RGB)
        return bytes;
    }

    private static byte[] MakeValidJpeg(int width, int height)
    {
        // SOI (FF D8) + SOF0 segment (FF C0, length=17 BE, precision=8, height BE, width BE, components=3, ...).
        // Keep it minimal: just enough for SOFn scanner.
        var bytes = new List<byte> { 0xFF, 0xD8 };
        // SOF0 marker
        bytes.Add(0xFF); bytes.Add(0xC0);
        // length = 17 (BE)
        bytes.Add(0x00); bytes.Add(0x11);
        bytes.Add(8); // precision
        bytes.Add((byte)((height >> 8) & 0xFF)); bytes.Add((byte)(height & 0xFF));
        bytes.Add((byte)((width >> 8) & 0xFF)); bytes.Add((byte)(width & 0xFF));
        bytes.Add(3); // components
        // 3 components * 3 bytes each = 9 bytes
        for (var i = 0; i < 9; i++) bytes.Add(0);
        // EOI
        bytes.Add(0xFF); bytes.Add(0xD9);
        return bytes.ToArray();
    }

    private static byte[] MakeValidWebpVp8x(int width, int height)
    {
        // RIFF[4] size[4 LE] WEBP[4] VP8X[4] chunkSize[4 LE]=10 flags[1] reserved[3]
        // canvasWidthMinusOne[3 LE] canvasHeightMinusOne[3 LE]
        var bytes = new byte[30];
        bytes[0] = (byte)'R'; bytes[1] = (byte)'I'; bytes[2] = (byte)'F'; bytes[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 22u);
        bytes[8] = (byte)'W'; bytes[9] = (byte)'E'; bytes[10] = (byte)'B'; bytes[11] = (byte)'P';
        bytes[12] = (byte)'V'; bytes[13] = (byte)'P'; bytes[14] = (byte)'8'; bytes[15] = (byte)'X';
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 10u);
        bytes[20] = 0; // flags
        bytes[21] = 0; bytes[22] = 0; bytes[23] = 0; // reserved
        var w = (uint)(width - 1);
        var h = (uint)(height - 1);
        bytes[24] = (byte)(w & 0xFF);
        bytes[25] = (byte)((w >> 8) & 0xFF);
        bytes[26] = (byte)((w >> 16) & 0xFF);
        bytes[27] = (byte)(h & 0xFF);
        bytes[28] = (byte)((h >> 8) & 0xFF);
        bytes[29] = (byte)((h >> 16) & 0xFF);
        return bytes;
    }

    private static byte[] MakeMinimalWebp(string chunkFourCC)
    {
        // RIFF + size + WEBP + chunkFourCC + chunkSize=0 (no dim parsing).
        var bytes = new byte[20];
        bytes[0] = (byte)'R'; bytes[1] = (byte)'I'; bytes[2] = (byte)'F'; bytes[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 12u);
        bytes[8] = (byte)'W'; bytes[9] = (byte)'E'; bytes[10] = (byte)'B'; bytes[11] = (byte)'P';
        bytes[12] = (byte)chunkFourCC[0]; bytes[13] = (byte)chunkFourCC[1];
        bytes[14] = (byte)chunkFourCC[2]; bytes[15] = (byte)chunkFourCC[3];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 0u);
        return bytes;
    }
}
