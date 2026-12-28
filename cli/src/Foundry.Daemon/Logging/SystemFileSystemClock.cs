// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Logging;

/// <summary>Production <see cref="IFileSystemClock"/> backed by <see cref="DateTimeOffset.UtcNow"/>.</summary>
internal sealed class SystemFileSystemClock : IFileSystemClock
{
    public static readonly SystemFileSystemClock Instance = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
