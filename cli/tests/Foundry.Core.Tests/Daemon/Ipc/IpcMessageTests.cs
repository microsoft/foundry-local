// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc;

namespace Foundry.Core.Tests.Daemon.Ipc;

public class IpcMessageTests
{
    private static readonly JsonSerializerOptions PolymorphicOptions = new()
    {
        TypeInfoResolver = IpcJsonContext.Default,
    };

    [Fact]
    [Trait("Category", "Unit")]
    public void IpcRequest_RoundTripsThroughIpcMessage()
    {
        var original = new IpcRequest("daemon.status", JsonDocument.Parse("{}").RootElement)
        {
            CorrelationId = "cid-1",
        };

        var json = JsonSerializer.Serialize<IpcMessage>(original, IpcJsonContext.Default.IpcMessage);
        var deserialized = JsonSerializer.Deserialize<IpcMessage>(json, IpcJsonContext.Default.IpcMessage);

        var roundtripped = Assert.IsType<IpcRequest>(deserialized);
        Assert.Equal("cid-1", roundtripped.CorrelationId);
        Assert.Equal("daemon.status", roundtripped.OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IpcResponse_RoundTripsThroughIpcMessage()
    {
        var original = new IpcResponse("daemon.status", JsonDocument.Parse("{\"state\":\"ready\"}").RootElement)
        {
            CorrelationId = "cid-2",
        };

        var json = JsonSerializer.Serialize<IpcMessage>(original, IpcJsonContext.Default.IpcMessage);
        var deserialized = JsonSerializer.Deserialize<IpcMessage>(json, IpcJsonContext.Default.IpcMessage);

        var roundtripped = Assert.IsType<IpcResponse>(deserialized);
        Assert.Equal("cid-2", roundtripped.CorrelationId);
        Assert.Equal("daemon.status", roundtripped.OpId);
        Assert.Equal("ready", roundtripped.Result.GetProperty("state").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IpcProgress_RoundTripsThroughIpcMessage()
    {
        var payload = JsonDocument.Parse("{\"bytes\":1024}").RootElement;
        var original = new IpcProgress("model.download", "downloading", 42.5, "downloading bytes", payload)
        {
            CorrelationId = "cid-3",
        };

        var json = JsonSerializer.Serialize<IpcMessage>(original, IpcJsonContext.Default.IpcMessage);
        var deserialized = JsonSerializer.Deserialize<IpcMessage>(json, IpcJsonContext.Default.IpcMessage);

        var roundtripped = Assert.IsType<IpcProgress>(deserialized);
        Assert.Equal("downloading", roundtripped.Stage);
        Assert.Equal(42.5, roundtripped.Percent);
        Assert.Equal("downloading bytes", roundtripped.Message);
        Assert.Equal(1024, roundtripped.Payload.GetProperty("bytes").GetInt32());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IpcStreamEvent_RoundTripsThroughIpcMessage()
    {
        var payload = JsonDocument.Parse("\"hello\"").RootElement;
        var original = new IpcStreamEvent("chat.complete", "token", payload)
        {
            CorrelationId = "cid-4",
        };

        var json = JsonSerializer.Serialize<IpcMessage>(original, IpcJsonContext.Default.IpcMessage);
        var deserialized = JsonSerializer.Deserialize<IpcMessage>(json, IpcJsonContext.Default.IpcMessage);

        var roundtripped = Assert.IsType<IpcStreamEvent>(deserialized);
        Assert.Equal("token", roundtripped.EventType);
        Assert.Equal("hello", roundtripped.Payload.GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IpcError_RoundTripsThroughIpcMessage()
    {
        var payload = JsonDocument.Parse("{\"state\":\"initializing\"}").RootElement;
        var original = new IpcError("catalog.list", IpcErrorKinds.DaemonNotReady, "EP install in progress", payload)
        {
            CorrelationId = "cid-5",
        };

        var json = JsonSerializer.Serialize<IpcMessage>(original, IpcJsonContext.Default.IpcMessage);
        var deserialized = JsonSerializer.Deserialize<IpcMessage>(json, IpcJsonContext.Default.IpcMessage);

        var roundtripped = Assert.IsType<IpcError>(deserialized);
        Assert.Equal(IpcErrorKinds.DaemonNotReady, roundtripped.ErrorKind);
        Assert.Equal("EP install in progress", roundtripped.Message);
        Assert.Equal("initializing", roundtripped.Payload.GetProperty("state").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonHandshakeMessage_RoundTripsThroughIpcMessage()
    {
        var original = new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "0.1.0")
        {
            CorrelationId = "hs-1",
        };

        var json = JsonSerializer.Serialize<IpcMessage>(original, IpcJsonContext.Default.IpcMessage);
        var deserialized = JsonSerializer.Deserialize<IpcMessage>(json, IpcJsonContext.Default.IpcMessage);

        var roundtripped = Assert.IsType<DaemonHandshakeMessage>(deserialized);
        Assert.Equal(HandshakeRoles.Client, roundtripped.Role);
        Assert.Equal(ProtocolVersion.Current, roundtripped.ProtocolVersion);
        Assert.Equal("0.1.0", roundtripped.AppVersion);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IpcMessage_DiscriminatorPropertyIsKind()
    {
        var msg = new IpcRequest("daemon.status", JsonDocument.Parse("{}").RootElement);
        var json = JsonSerializer.Serialize<IpcMessage>(msg, IpcJsonContext.Default.IpcMessage);
        Assert.Contains("\"kind\":\"request\"", json);
    }
}
