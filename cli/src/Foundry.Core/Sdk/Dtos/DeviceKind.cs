// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Mirror of the SDK's <c>DeviceType</c> kept inside our DTO surface so
/// callers don't need to reference <c>Microsoft.AI.Foundry.Local</c>.
/// </summary>
public enum DeviceKind
{
    Unknown = 0,
    Cpu,
    Gpu,
    Npu,
}
