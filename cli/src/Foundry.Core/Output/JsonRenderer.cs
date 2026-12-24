// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Foundry.Core.Errors;

namespace Foundry.Core.Output;

/// <summary>
/// JSON-mode <see cref="IOutputRenderer"/>. Emits one JSON object per call to
/// the configured <see cref="TextWriter"/> followed by a single newline so
/// streaming consumers can line-split.
/// </summary>
/// <remarks>
/// <para>
/// All envelope serialization is hand-written through <see cref="Utf8JsonWriter"/>
/// so no reflection-based serializer is required and the renderer is
/// AOT- and trim-clean. Callers who need to serialize a custom DTO supply
/// a source-generated <see cref="JsonTypeInfo{T}"/> via <see cref="RenderJson{T}"/>.
/// </para>
/// <para>
/// Output is UTF-8 with no ANSI escapes, ever.
/// </para>
/// </remarks>
public sealed class JsonRenderer : IOutputRenderer
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // Compact: scripts pipe this directly to `jq` / `ConvertFrom-Json` and
        // benefit from one-object-per-line framing rather than indented blocks.
        Indented = false,
        // Encoder defaults are fine — we control all property names.
    };

    private readonly TextWriter _writer;

    /// <summary>
    /// Creates a JSON renderer that writes to <see cref="Console.Out"/>.
    /// </summary>
    public JsonRenderer() : this(Console.Out)
    {
    }

    /// <summary>
    /// Creates a JSON renderer that writes to <paramref name="writer"/>. Used by
    /// tests and by error-handler middleware that needs to target stderr.
    /// </summary>
    public JsonRenderer(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
    }

    /// <inheritdoc />
    public void RenderSuccess(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        WriteObject(static (w, msg) =>
        {
            w.WriteBoolean("success", true);
            w.WriteString("message", msg);
        }, message);
    }

    /// <inheritdoc />
    public void RenderWarning(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        WriteObject(static (w, msg) =>
        {
            w.WriteBoolean("success", true);
            w.WriteString("warning", msg);
        }, message);
    }

    /// <inheritdoc />
    public void RenderInfo(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        WriteObject(static (w, msg) =>
        {
            w.WriteBoolean("success", true);
            w.WriteString("info", msg);
        }, message);
    }

    /// <inheritdoc />
    public void RenderLegend(IReadOnlyList<LegendLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        // Text-only affordance; JSON commands emit only the typed response.
    }

    /// <inheritdoc />
    public void RenderActionHeader(string action, string label, string? suffix = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(label);
        // JSON mode produces one object per response. The
        // banner is purely a UX affordance for text mode, so we emit nothing
        // here — the caller's success / error envelope is the canonical signal.
    }

    /// <inheritdoc />
    public void RenderError(FoundryException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // Cancellation is a clean exit — no envelope emitted.
        if (exception.ErrorCode == ErrorCode.Cancelled)
        {
            return;
        }

        WriteObject(static (w, ex) =>
        {
            w.WriteStartObject("error");
            w.WriteString("code", ex.ErrorCode.ToWireString());
            w.WriteString("message", ex.Message);
            if (!string.IsNullOrWhiteSpace(ex.Hint))
            {
                w.WriteString("hint", ex.Hint);
            }
            w.WriteEndObject();
        }, exception);
    }

    /// <inheritdoc />
    public void RenderTable<T>(IEnumerable<T> rows, IReadOnlyList<TableColumn<T>> columns)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteStartArray("items");
            foreach (var row in rows)
            {
                w.WriteStartObject();
                foreach (var col in columns)
                {
                    w.WriteString(col.Header, col.Accessor(row));
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        WriteBufferLine(buffer);
    }

    /// <inheritdoc />
    public void RenderJson<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            // JsonSerializer.Serialize with a JsonTypeInfo is AOT-safe — the
            // caller's source-generated context provides the metadata.
            JsonSerializer.Serialize(w, value, typeInfo);
        }
        WriteBufferLine(buffer);
    }

    /// <inheritdoc />
    public Task RenderProgressAsync(
        string description,
        Func<IProgressReporter, CancellationToken, Task> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(work);

        // JSON mode produces one object per response.
        // Progress bars would interleave non-JSON noise into stdout, so we run
        // the work silently and let the caller emit the final envelope.
        return work(NullProgressReporter.Instance, cancellationToken);
    }

    /// <summary>
    /// Writes a single-object envelope built by <paramref name="build"/> using
    /// the supplied <paramref name="state"/> (avoids closure allocations on the
    /// hot path).
    /// </summary>
    private void WriteObject<TState>(Action<Utf8JsonWriter, TState> build, TState state)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            build(w, state);
            w.WriteEndObject();
        }
        WriteBufferLine(buffer);
    }

    private void WriteBufferLine(MemoryStream buffer)
    {
        // Utf8JsonWriter writes UTF-8 bytes; decode once into the configured
        // TextWriter so test harnesses and stdout share a single code path.
        var json = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        _writer.WriteLine(json);
    }

    private sealed class NullProgressReporter : IProgressReporter
    {
        public static readonly NullProgressReporter Instance = new();
        public void Report(double percent, string? status = null) { /* json mode: silent */ }
    }
}
