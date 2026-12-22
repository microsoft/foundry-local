// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Daemon.Sdk;
using Microsoft.AI.Foundry.Local;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class SdkErrorMappingTests
{
    [Theory]
    [InlineData(false, FoundryLocalErrorCode.NotImplemented, ErrorCode.InternalError)]
    [InlineData(true, FoundryLocalErrorCode.NotImplemented, ErrorCode.InternalError)]
    [InlineData(false, FoundryLocalErrorCode.InvalidArgument, ErrorCode.InvalidArgument)]
    [InlineData(true, FoundryLocalErrorCode.InvalidArgument, ErrorCode.InvalidArgument)]
    [InlineData(false, FoundryLocalErrorCode.InvalidUsage, ErrorCode.InvalidArgument)]
    [InlineData(true, FoundryLocalErrorCode.InvalidUsage, ErrorCode.InvalidArgument)]
    public void MissingCudaProvider_ExplainsExternalRuntimePrerequisites(
        bool wrapped, FoundryLocalErrorCode sdkCode, ErrorCode expectedCode)
    {
        var native = new FoundryLocalException(
            "This model requires CUDAExecutionProvider which is not registered.",
            sdkCode);
        var exception = wrapped ? new FoundryLocalException("Model load failed.", native) : native;

        var mapped = SdkErrorMapping.ToException(exception, CancellationToken.None);

        Assert.Equal(expectedCode, mapped.ErrorCode);
        Assert.Same(exception, mapped.InnerException);
        Assert.Contains("CUDA", mapped.Hint);
        Assert.Contains("cuDNN", mapped.Hint);
        Assert.Contains("PATH", mapped.Hint);
        Assert.Contains("foundry server restart", mapped.Hint);
    }
}
