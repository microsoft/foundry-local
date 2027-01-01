// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Sdk;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class WindowsCudaRuntimeSearchPathTests
{
    [Fact]
    public void FindRuntimeDirectories_SelectsExternalRuntimesWithoutAddingOtherPathEntries()
    {
        var root = Directory.CreateTempSubdirectory("foundry-cuda-search-");
        try
        {
            var cuda = Directory.CreateDirectory(Path.Combine(root.FullName, "cuda")).FullName;
            var cudnn = Directory.CreateDirectory(Path.Combine(root.FullName, "cudnn")).FullName;
            File.WriteAllText(Path.Combine(cuda, "cudart64_12.dll"), string.Empty);
            File.WriteAllText(Path.Combine(cudnn, "cudnn64_9.dll"), string.Empty);
            var path = string.Join(Path.PathSeparator,
                string.Empty, ".", "relative", Path.Combine(root.FullName, "missing"),
                root.FullName, $"\"{cuda}\"", cudnn, cuda);

            var directories = WindowsCudaRuntimeSearchPath.FindRuntimeDirectories(path);

            Assert.Equal([cuda, cudnn], directories);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void FindRuntimeDirectories_RecognizesSplitBlasAndCuda13Installations()
    {
        var root = Directory.CreateTempSubdirectory("foundry-cuda-search-");
        try
        {
            var blas = Directory.CreateDirectory(Path.Combine(root.FullName, "blas")).FullName;
            var cuda = Directory.CreateDirectory(Path.Combine(root.FullName, "cuda13")).FullName;
            File.WriteAllText(Path.Combine(blas, "cublasLt64_12.dll"), string.Empty);
            File.WriteAllText(Path.Combine(cuda, "cudart64_13.dll"), string.Empty);

            Assert.Equal([blas, cuda], WindowsCudaRuntimeSearchPath.FindRuntimeDirectories(
                string.Join(Path.PathSeparator, blas, cuda)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
