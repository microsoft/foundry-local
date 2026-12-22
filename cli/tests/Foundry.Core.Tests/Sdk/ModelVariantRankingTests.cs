// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk;

public sealed class ModelVariantRankingTests
{
    [Theory]
    [Trait("Category", "Unit")]
    // NPU beats everything regardless of provider.
    [InlineData(DeviceKind.Npu, "QNNExecutionProvider", 0)]
    // Vendor GPU (anything not CUDA/WebGPU) is the top GPU tier.
    [InlineData(DeviceKind.Gpu, "NvTensorRTRTXExecutionProvider", 1)]
    [InlineData(DeviceKind.Gpu, "OpenVINOExecutionProvider", 1)]
    [InlineData(DeviceKind.Gpu, "VitisAIExecutionProvider", 1)]
    [InlineData(DeviceKind.Gpu, "SomeFutureExecutionProvider", 1)]
    // CUDA then WebGPU rank below vendor GPU.
    [InlineData(DeviceKind.Gpu, "CUDAExecutionProvider", 2)]
    [InlineData(DeviceKind.Gpu, "WebGpuExecutionProvider", 3)]
    [InlineData(DeviceKind.Gpu, null, 5)]
    // CPU, then unknown, come last.
    [InlineData(DeviceKind.Cpu, "CPUExecutionProvider", 4)]
    [InlineData(DeviceKind.Unknown, null, 5)]
    public void GetRank_UsesAcceleratorPreference(DeviceKind device, string? ep, int expected)
    {
        Assert.Equal(expected, ModelVariantRanking.GetRank(device, ep));
    }
}
