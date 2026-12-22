// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Core.Tests.Errors;

public class ErrorCodeTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(ErrorCode.InternalError, 1)]
    [InlineData(ErrorCode.InvalidArgument, 2)]
    [InlineData(ErrorCode.UnknownCommand, 2)]
    [InlineData(ErrorCode.ModelNotFound, 3)]
    [InlineData(ErrorCode.ServerError, 4)]
    [InlineData(ErrorCode.NetworkError, 5)]
    [InlineData(ErrorCode.SslError, 5)]
    [InlineData(ErrorCode.PermissionError, 6)]
    [InlineData(ErrorCode.FileIoError, 6)]
    [InlineData(ErrorCode.OutOfMemory, 1)]
    [InlineData(ErrorCode.GenerationLimit, 7)]
    [InlineData(ErrorCode.Cancelled, 130)]
    public void ToExitCode_MatchesDesignTable(ErrorCode code, int expected)
    {
        Assert.Equal(expected, code.ToExitCode());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(ErrorCode.InternalError, "INTERNAL_ERROR")]
    [InlineData(ErrorCode.InvalidArgument, "INVALID_ARGUMENT")]
    [InlineData(ErrorCode.UnknownCommand, "UNKNOWN_COMMAND")]
    [InlineData(ErrorCode.ModelNotFound, "MODEL_NOT_FOUND")]
    [InlineData(ErrorCode.ServerError, "SERVER_ERROR")]
    [InlineData(ErrorCode.NetworkError, "NETWORK_ERROR")]
    [InlineData(ErrorCode.SslError, "SSL_ERROR")]
    [InlineData(ErrorCode.PermissionError, "PERMISSION_ERROR")]
    [InlineData(ErrorCode.FileIoError, "FILE_IO_ERROR")]
    [InlineData(ErrorCode.OutOfMemory, "OUT_OF_MEMORY")]
    [InlineData(ErrorCode.GenerationLimit, "GENERATION_LIMIT")]
    [InlineData(ErrorCode.Cancelled, "CANCELLED")]
    public void ToWireString_IsUpperSnakeCase(ErrorCode code, string expected)
    {
        Assert.Equal(expected, code.ToWireString());
    }
}
