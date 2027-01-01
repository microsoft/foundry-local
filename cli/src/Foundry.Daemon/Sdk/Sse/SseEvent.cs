// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Sdk.Sse;

/// <summary>
/// One Server-Sent Events frame: the optional <c>event:</c> name and the
/// concatenated <c>data:</c> payload (multi-line <c>data:</c> fields
/// joined with <c>\n</c> per the SSE specification).
/// </summary>
internal readonly record struct SseEvent(string EventType, string Data);
