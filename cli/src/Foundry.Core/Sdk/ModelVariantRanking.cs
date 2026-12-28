// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

/// <summary>
/// Orders <c>model list</c> presentation by hardware preference.
/// Does not select model variants; selection belongs to the SDK. Lower rank wins.
/// </summary>
public static class ModelVariantRanking
{
    public static int GetRank(DeviceKind device, string? executionProvider) => device switch
    {
        DeviceKind.Npu => 0,
        DeviceKind.Gpu => GetGpuRank(executionProvider),
        DeviceKind.Cpu => 4,
        _ => 5,
    };

    private static int GetGpuRank(string? executionProvider)
    {
        if (string.IsNullOrEmpty(executionProvider))
        {
            return 5;
        }
        if (executionProvider.Contains("WebGpu", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }
        if (executionProvider.Contains("CUDA", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }
        return 1;
    }
}
