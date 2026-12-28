// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Output;

namespace Foundry.Core.Tests.Output;

/// <summary>
/// Unit tests for <see cref="JsonRenderer"/>. These tests pin the wire schema
/// and verify ANSI-free output regardless of input.
/// </summary>
public class JsonRendererTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void RenderSuccess_EmitsSuccessTrueWithMessage()
    {
        var (renderer, writer) = CreateRenderer();

        renderer.RenderSuccess("Model loaded.");

        using var doc = ParseSingleObject(writer.ToString());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("Model loaded.", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderWarning_EmitsSuccessTrueWithWarningField()
    {
        var (renderer, writer) = CreateRenderer();

        renderer.RenderWarning("Context window nearly full.");

        using var doc = ParseSingleObject(writer.ToString());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("Context window nearly full.",
            doc.RootElement.GetProperty("warning").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderInfo_EmitsSuccessTrueWithInfoField()
    {
        var (renderer, writer) = CreateRenderer();

        renderer.RenderInfo("Server running on port 5273");

        using var doc = ParseSingleObject(writer.ToString());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("Server running on port 5273",
            doc.RootElement.GetProperty("info").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderError_EmitsCanonicalErrorEnvelope()
    {
        var (renderer, writer) = CreateRenderer();
        var ex = new ModelNotFoundException("phi-5-mini");

        renderer.RenderError(ex);

        using var doc = ParseSingleObject(writer.ToString());
        var error = doc.RootElement.GetProperty("error");
        // Canonical wire schema.
        Assert.Equal("MODEL_NOT_FOUND", error.GetProperty("code").GetString());
        Assert.Contains("phi-5-mini", error.GetProperty("message").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("hint").GetString()));
        // No top-level success field on errors — just `error`.
        Assert.False(doc.RootElement.TryGetProperty("success", out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderError_NoHint_OmitsHintProperty()
    {
        var (renderer, writer) = CreateRenderer();
        var ex = new FoundryException(ErrorCode.InternalError, "boom");

        renderer.RenderError(ex);

        using var doc = ParseSingleObject(writer.ToString());
        var error = doc.RootElement.GetProperty("error");
        Assert.False(error.TryGetProperty("hint", out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderError_Cancelled_EmitsNothing()
    {
        // Ctrl+C is a clean exit — no envelope, even in JSON mode.
        var (renderer, writer) = CreateRenderer();
        var ex = new FoundryException(ErrorCode.Cancelled, "cancelled");

        renderer.RenderError(ex);

        Assert.Empty(writer.ToString().Trim());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderTable_EmitsItemsArrayWithHeaderKeyedObjects()
    {
        var (renderer, writer) = CreateRenderer();
        var rows = new[]
        {
            new SampleRow("phi-4-mini", 3200000000L),
            new SampleRow("qwen2.5-coder-7b", 7100000000L),
        };
        var columns = new[]
        {
            new TableColumn<SampleRow>("Name", r => r.Name),
            new TableColumn<SampleRow>("Bytes", r => r.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };

        renderer.RenderTable(rows, columns);

        using var doc = ParseSingleObject(writer.ToString());
        var items = doc.RootElement.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("phi-4-mini", items[0].GetProperty("Name").GetString());
        Assert.Equal("3200000000", items[0].GetProperty("Bytes").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void RenderJson_WritesValueUsingSuppliedTypeInfo()
    {
        var (renderer, writer) = CreateRenderer();
        var payload = new SampleRow("alpha", 42);

        renderer.RenderJson(payload, SampleJsonContext.Default.SampleRow);

        using var doc = ParseSingleObject(writer.ToString());
        Assert.Equal("alpha", doc.RootElement.GetProperty("Name").GetString());
        Assert.Equal(42L, doc.RootElement.GetProperty("SizeBytes").GetInt64());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RenderProgressAsync_RunsWorkSilentlyAndCompletes()
    {
        var (renderer, writer) = CreateRenderer();
        var sawCallback = false;

        await renderer.RenderProgressAsync("downloading", (reporter, _) =>
        {
            // Reporter is a no-op in JSON mode but must exist and be safe to call.
            reporter.Report(50, "halfway");
            reporter.Report(100);
            sawCallback = true;
            return Task.CompletedTask;
        });

        Assert.True(sawCallback);
        // No intermediate progress envelope leaks to stdout in JSON mode.
        Assert.Empty(writer.ToString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AllRenders_NeverEmitAnsiEscapeBytes()
    {
        var (renderer, writer) = CreateRenderer();
        renderer.RenderSuccess("ok");
        renderer.RenderWarning("careful");
        renderer.RenderError(new ModelNotFoundException("x"));

        Assert.DoesNotContain('\x1b', writer.ToString());
    }

    private static (JsonRenderer Renderer, StringWriter Writer) CreateRenderer()
    {
        var writer = new StringWriter();
        return (new JsonRenderer(writer), writer);
    }

    private static JsonDocument ParseSingleObject(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        return JsonDocument.Parse(lines[0]);
    }

    public sealed class SampleRow
    {
        public string Name { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public SampleRow() { }
        public SampleRow(string name, long sizeBytes) { Name = name; SizeBytes = sizeBytes; }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonRendererTests.SampleRow))]
internal partial class SampleJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}
