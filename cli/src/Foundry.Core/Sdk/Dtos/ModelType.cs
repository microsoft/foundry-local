// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Coarse model classification derived from the SDK's <c>ModelInfo.Task</c>
/// field. Used for grouping/filtering in <c>model list</c>; never inferred
/// from alias heuristics.
/// </summary>
public enum ModelType
{
    /// <summary>SDK reported a task we don't have a dedicated bucket for.</summary>
    Unknown = 0,

    /// <summary>Chat / text generation (e.g. <c>chat-completion</c>).</summary>
    Chat,

    /// <summary>Speech recognition (e.g. <c>automatic-speech-recognition</c>).</summary>
    Speech,

    /// <summary>Text embedding (e.g. <c>feature-extraction</c>).</summary>
    Embedding,

    /// <summary>Multimodal language model (e.g. <c>vision-speech-language</c>).</summary>
    Multimodal,

    /// <summary>Candidate ranking model (task <c>ranking</c>).</summary>
    Ranking,

    /// <summary>Typed decision model (task <c>decision</c>).</summary>
    Decision,
}
