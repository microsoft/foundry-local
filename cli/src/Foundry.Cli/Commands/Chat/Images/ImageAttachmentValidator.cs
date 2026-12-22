// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using Foundry.Core.Errors;

namespace Foundry.Cli.Commands.Chat.Images;

/// <summary>
/// Validates a single local-file image path and synthesises an
/// <see cref="ImageAttachment"/>, plus aggregate per-request limits across
/// a batch of attachments. Pure static helper — no global file-system
/// dependencies (tests inject <see cref="IImageFileSystem"/>).
/// </summary>
public static class ImageAttachmentValidator
{
    public const int MaxPerImageBytes = 15 * 1024 * 1024;
    public const long MaxRequestBytes = 40L * 1024 * 1024;
    public const int MaxImages = 6;
    public const int MaxDimensionPx = 8192;

    public static ImageAttachment Validate(string rawPath, IImageFileSystem? fileSystem = null)
    {
        var fs = fileSystem ?? DefaultImageFileSystem.Instance;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Usage: /image <path>",
                hint: "Pass a path to a PNG, JPEG, or WEBP file.");
        }

        var path = rawPath.Trim().Trim('"');

        if (fs.IsDirectory(path))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{path}' is a directory, not an image file.");
        }

        if (!fs.FileExists(path))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"File not found: {path}");
        }

        long length;
        try
        {
            length = fs.GetLength(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Could not read '{path}': {ex.Message}");
        }

        if (length == 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{path}' is empty and is not a valid image.");
        }

        if (length > MaxPerImageBytes)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{path}' is larger than 15 MB and was rejected.",
                hint: "Resize or compress the image before attaching.");
        }

        byte[] bytes;
        try
        {
            bytes = fs.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Could not read '{path}': {ex.Message}");
        }

        var detected = DetectMimeType(bytes);
        if (detected is null)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{path}' doesn't look like a supported image (PNG, JPEG, or WEBP).");
        }

        var extensionMime = MimeForExtension(path);
        if (extensionMime is not null && !string.Equals(extensionMime, detected, StringComparison.Ordinal))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{path}' has a {Path.GetExtension(path)} extension but its content is {detected}.",
                hint: "Rename the file to match its real format, or re-export it.");
        }

        var (width, height) = TryReadDimensions(detected, bytes);

        if (width < 0 || height < 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{path}' has a malformed image header.");
        }

        if (width > MaxDimensionPx || height > MaxDimensionPx)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{path}' is {width}x{height}; the maximum supported dimension is {MaxDimensionPx}x{MaxDimensionPx}.",
                hint: "Resize the image before attaching.");
        }

        // PNG/JPEG headers were parsed and must report non-zero. WEBP non-VP8X
        // chunks are accepted with (0,0) because we deliberately skip their
        // dimension parsing.
        if (detected is "image/png" or "image/jpeg")
        {
            if (width == 0 || height == 0)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    $"'{path}' reports a zero dimension ({width}x{height}).");
            }
        }

        return new ImageAttachment(
            path,
            Path.GetFileName(path),
            detected,
            width,
            height,
            bytes);
    }

    public static void ValidateRequestLimits(IReadOnlyList<ImageAttachment> attachments)
    {
        ArgumentNullException.ThrowIfNull(attachments);

        if (attachments.Count > MaxImages)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Too many image attachments ({attachments.Count}); the per-turn limit is {MaxImages}.",
                hint: "Remove one or send fewer images per turn.");
        }

        long total = 0;
        foreach (var a in attachments)
        {
            total += a.Bytes.LongLength;
        }

        if (total > MaxRequestBytes)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Total image payload exceeds 40 MB ({total / (1024 * 1024)} MB).",
                hint: "Compress images or attach fewer per turn.");
        }
    }

    // --- Detection / parsing ----------------------------------------

    private static string? DetectMimeType(byte[] bytes)
    {
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return "image/png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return "image/webp";
        }

        return null;
    }

    private static string? MimeForExtension(string path)
    {
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
        {
            return null;
        }

        return ext.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => null,
        };
    }

    private static (int Width, int Height) TryReadDimensions(string mime, byte[] bytes)
    {
        try
        {
            return mime switch
            {
                "image/png" => ReadPngDimensions(bytes),
                "image/jpeg" => ReadJpegDimensions(bytes),
                "image/webp" => ReadWebpDimensions(bytes),
                _ => (0, 0),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
        {
            return (-1, -1);
        }
    }

    private static (int, int) ReadPngDimensions(byte[] bytes)
    {
        if (bytes.Length < 24)
        {
            return (-1, -1);
        }
        var w = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
        if (w > int.MaxValue || h > int.MaxValue)
        {
            return (-1, -1);
        }
        return ((int)w, (int)h);
    }

    private static (int, int) ReadJpegDimensions(byte[] bytes)
    {
        // Walk segments after SOI looking for a SOFn marker.
        var i = 2;
        while (i + 9 < bytes.Length)
        {
            if (bytes[i] != 0xFF)
            {
                return (-1, -1);
            }
            // Skip padding 0xFF bytes.
            while (i < bytes.Length && bytes[i] == 0xFF)
            {
                i++;
            }
            if (i >= bytes.Length)
            {
                return (-1, -1);
            }
            var marker = bytes[i];
            i++;
            // SOI / EOI / standalone markers have no length payload.
            if (marker == 0xD8 || marker == 0xD9 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }
            if (i + 2 > bytes.Length)
            {
                return (-1, -1);
            }
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i, 2));
            if (segLen < 2)
            {
                return (-1, -1);
            }
            // SOFn markers: C0..C3, C5..C7, C9..CB, CD..CF
            var isSof =
                (marker >= 0xC0 && marker <= 0xC3) ||
                (marker >= 0xC5 && marker <= 0xC7) ||
                (marker >= 0xC9 && marker <= 0xCB) ||
                (marker >= 0xCD && marker <= 0xCF);
            if (isSof)
            {
                if (i + 7 > bytes.Length)
                {
                    return (-1, -1);
                }
                var h = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i + 3, 2));
                var w = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i + 5, 2));
                return (w, h);
            }
            i += segLen;
        }
        return (-1, -1);
    }

    private static (int, int) ReadWebpDimensions(byte[] bytes)
    {
        // Only VP8X carries explicit canvas dimensions in a stable offset.
        // VP8 (lossy) / VP8L (lossless) need bitstream parsing; we skip them
        // and rely on the per-image byte cap for safety.
        if (bytes.Length < 30)
        {
            return (0, 0);
        }
        if (bytes[12] != (byte)'V' || bytes[13] != (byte)'P' || bytes[14] != (byte)'8' || bytes[15] != (byte)'X')
        {
            return (0, 0);
        }
        var w = (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
        var h = (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
        return (w, h);
    }
}
