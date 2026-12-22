// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>Role of a turn in a chat conversation.</summary>
public enum ChatRole
{
    System = 0,
    User,
    Assistant,
    Tool,
}

/// <summary>Single chat message — request or response side.</summary>
public sealed class ChatMessage
{
    public required ChatRole Role { get; init; }
    public required string Content { get; init; }
}
