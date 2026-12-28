// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Chat.Slash;

[Trait("Category", "Unit")]
public class ImageSlashCommandTests
{
    [Fact]
    public async Task ExecuteAsync_EmptyArgument_RendersUsageError()
    {
        var (cmd, ctx, renderer) = Build();

        var result = await cmd.ExecuteAsync(ctx, string.Empty, CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        Assert.Empty(ctx.PendingImages);
        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Contains("Usage", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_ValidPng_QueuesImageAndRendersSuccess()
    {
        var bytes = TestImages.MinimalPng(10, 20);
        var fs = new FakeImageFileSystem();
        var path = Path.Combine(Path.GetTempPath(), "hello.png");
        fs.Add(path, bytes);

        var (cmd, ctx, renderer) = Build(fs);

        var result = await cmd.ExecuteAsync(ctx, path, CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        var attached = Assert.Single(ctx.PendingImages);
        Assert.Equal("hello.png", attached.FileName);
        Assert.Equal("image/png", attached.MimeType);
        Assert.Equal(10, attached.WidthPx);
        Assert.Equal(20, attached.HeightPx);

        var success = Assert.Single(renderer.Successes);
        Assert.Contains("hello.png", success, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_QuotedPath_IsStrippedBeforeValidation()
    {
        var bytes = TestImages.MinimalPng(4, 4);
        var fs = new FakeImageFileSystem();
        fs.Add(@"C:\My Pics\a.png", bytes);

        var (cmd, ctx, _) = Build(fs);

        var result = await cmd.ExecuteAsync(ctx, "\"C:\\My Pics\\a.png\"", CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        Assert.Single(ctx.PendingImages);
    }

    [Fact]
    public async Task ExecuteAsync_FileNotFound_RendersErrorAndDoesNotQueue()
    {
        var fs = new FakeImageFileSystem();
        var (cmd, ctx, renderer) = Build(fs);

        var result = await cmd.ExecuteAsync(ctx, @"C:\missing.png", CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        Assert.Empty(ctx.PendingImages);
        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Contains("not found", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_PerRequestImageCountAlreadyAtCap_Rejects()
    {
        var fs = new FakeImageFileSystem();
        // Pre-fill with the max allowed
        var (cmd, ctx, renderer) = Build(fs);
        for (var i = 0; i < ImageAttachmentValidator.MaxImages; i++)
        {
            ctx.PendingImages.Add(new ImageAttachment(
                $@"C:\pre{i}.png", $"pre{i}.png", "image/png", 8, 8, new byte[] { 1 }));
        }

        fs.Add(@"C:\one_more.png", TestImages.MinimalPng(8, 8));

        var result = await cmd.ExecuteAsync(ctx, @"C:\one_more.png", CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        Assert.Equal(ImageAttachmentValidator.MaxImages, ctx.PendingImages.Count);
        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Contains("limit", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_MultipleValidImages_AppendsInOrder()
    {
        var fs = new FakeImageFileSystem();
        var first = Path.Combine(Path.GetTempPath(), "a.png");
        var second = Path.Combine(Path.GetTempPath(), "b.png");
        fs.Add(first, TestImages.MinimalPng(4, 4));
        fs.Add(second, TestImages.MinimalPng(8, 8));

        var (cmd, ctx, _) = Build(fs);

        await cmd.ExecuteAsync(ctx, first, CancellationToken.None);
        await cmd.ExecuteAsync(ctx, second, CancellationToken.None);

        Assert.Equal(2, ctx.PendingImages.Count);
        Assert.Equal("a.png", ctx.PendingImages[0].FileName);
        Assert.Equal("b.png", ctx.PendingImages[1].FileName);
    }

    [Fact]
    public void Registered_InRouter_OnlyWhenModelIsMultimodal()
    {
        var multimodalRouter = ChatCommandTree.BuildSlashCommandRouter(modelType: ModelType.Multimodal);
        Assert.Contains(multimodalRouter.Commands, c => c.Name == "image");
    }

    [Fact]
    public void NotRegistered_InRouter_WhenModelIsChat()
    {
        var chatRouter = ChatCommandTree.BuildSlashCommandRouter(modelType: ModelType.Chat);
        Assert.DoesNotContain(chatRouter.Commands, c => c.Name == "image");
    }

    [Fact]
    public void NotRegistered_InRouter_WhenModelTypeIsNotProvided()
    {
        // Defensive default: callers must opt in explicitly.
        var router = ChatCommandTree.BuildSlashCommandRouter();
        Assert.DoesNotContain(router.Commands, c => c.Name == "image");
    }

    [Fact]
    public async Task ImageSlashCommand_NotInvokable_WhenNotRegistered_FallsThroughToUnknown()
    {
        // Build a router as we would for a chat-only model.
        var router = ChatCommandTree.BuildSlashCommandRouter(modelType: ModelType.Chat);
        var renderer = new CapturingRenderer();
        var ctx = new ChatSessionContext(
            new ChatConversation(),
            renderer,
            new SlashCommandRouterTests.TestMarkdownRenderer(),
            router,
            new ModelDetail { Alias = "phi", Id = "phi-cpu", DisplayName = "Phi", Type = ModelType.Chat });

        var result = await router.DispatchAsync("/image C:\\x.png", ctx, CancellationToken.None);

        Assert.Equal(SlashResult.Continue, result);
        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Contains("Unknown slash command", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_ValidPng_AppendsPendingCountToSuccessMessage()
    {
        var bytes = TestImages.MinimalPng(10, 10);
        var fs = new FakeImageFileSystem();
        fs.Add(@"C:\one.png", bytes);
        fs.Add(@"C:\two.png", bytes);

        var (cmd, ctx, renderer) = Build(fs);

        await cmd.ExecuteAsync(ctx, @"C:\one.png", CancellationToken.None);
        await cmd.ExecuteAsync(ctx, @"C:\two.png", CancellationToken.None);

        Assert.Equal(2, renderer.Successes.Count);
        Assert.Contains("1 pending", renderer.Successes[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2 pending", renderer.Successes[1], StringComparison.OrdinalIgnoreCase);
    }

    private static (ImageSlashCommand Command, ChatSessionContext Context, CapturingRenderer Renderer) Build(
        FakeImageFileSystem? fs = null)
    {
        var renderer = new CapturingRenderer();
        var router = new SlashCommandRouter();
        var ctx = new ChatSessionContext(
            new ChatConversation(),
            renderer,
            new SlashCommandRouterTests.TestMarkdownRenderer(),
            router,
            new ModelDetail
            {
                Alias = "vlm",
                Id = "vlm-cpu",
                DisplayName = "VLM",
                Type = ModelType.Multimodal,
            });
        var cmd = new ImageSlashCommand(fs ?? new FakeImageFileSystem());
        return (cmd, ctx, renderer);
    }
}

internal sealed class FakeImageFileSystem : IImageFileSystem
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal);

    public void Add(string path, byte[] bytes) => _files[path] = bytes;
    public void AddDirectory(string path) => _directories.Add(path);

    public bool FileExists(string path) => _files.ContainsKey(path);
    public bool IsDirectory(string path) => _directories.Contains(path);
    public long GetLength(string path) => _files[path].LongLength;
    public byte[] ReadAllBytes(string path) => _files[path];
}

internal static class TestImages
{
    /// <summary>
    /// Builds a synthetic PNG byte sequence whose 8-byte signature and IHDR
    /// chunk are valid enough for <see cref="ImageAttachmentValidator"/> to
    /// detect MIME type and parse dimensions. The remaining bytes are
    /// padding — no actual pixel decoding occurs in tests.
    /// </summary>
    public static byte[] MinimalPng(int width, int height)
    {
        var bytes = new byte[64];
        // PNG signature.
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        bytes[4] = 0x0D;
        bytes[5] = 0x0A;
        bytes[6] = 0x1A;
        bytes[7] = 0x0A;
        // IHDR header has width @ 16..19, height @ 20..23 (big-endian).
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
