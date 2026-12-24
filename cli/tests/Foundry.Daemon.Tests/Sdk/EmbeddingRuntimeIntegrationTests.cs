// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;
using Xunit.Abstractions;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Integration")]
[Collection(nameof(EmbeddingRuntimeCollection))]
public sealed class EmbeddingRuntimeIntegrationTests(ITestOutputHelper output)
{
    [CachedEmbeddingModelFact]
    public async Task CachedModel_GeneratesOrderedVectorsAndUsage_ThenCancelsAndUnloads()
    {
        var modelId = Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_EMBEDDING_MODEL")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var logsDir = Path.Combine(Path.GetTempPath(), $"foundry-embedding-{Guid.NewGuid():N}");
        try
        {
            await using var factory = new FoundryManagerFactory(port: 0, logsDir: logsDir);
            var manager = await factory.GetAsync(token);
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOUNDRY_LOCAL_CUDA_EP_LIBRARY")))
            {
                var cuda = Assert.Single(manager.DiscoverEps(), ep =>
                    ep.Name is "CUDA" or "CUDAExecutionProvider");
                await manager.DownloadAndRegisterEpsAsync([cuda.Name], token);
                Assert.Contains(manager.DiscoverEps(), ep => ep.Name == cuda.Name && ep.IsRegistered);
            }
            var catalogProvider = new CatalogProvider(factory);
            var catalog = new ModelCatalogService(catalogProvider);
            var resolution = await ModelCatalogService.ResolveModelAsync(catalogProvider, modelId, token);
            var model = resolution.Model;
            Assert.NotNull(model);
            Assert.True(await model.IsCachedAsync(token), "Use an already-cached model; this test never downloads models.");
            await model.LoadAsync(token);
            await using var embeddings = new EmbeddingService(catalog, new SdkEmbeddingBackend(catalogProvider));
            string[] inputs = ["The cat sits on the mat.", "A spacecraft travels to Jupiter."];
            var singles = new List<EmbeddingResult>();
            foreach (var input in inputs)
            {
                var result = await embeddings.GenerateAsync(model.Id, [input], token);
                ValidateResult(result, model.Id, 1);
                singles.Add(result);
            }
            var batch = await embeddings.GenerateAsync(model.Id, inputs, token);
            ValidateResult(batch, model.Id, inputs.Length);
            for (var i = 0; i < inputs.Length; i++)
            {
                var expected = Assert.Single(singles[i].Embeddings);
                Assert.Equal(expected.Length, batch.Embeddings[i].Length);
                for (var dimension = 0; dimension < expected.Length; dimension++)
                {
                    Assert.InRange(Math.Abs(expected[dimension] - batch.Embeddings[i][dimension]), 0, 0.0001f);
                }
            }
            Assert.False(batch.Embeddings[0].SequenceEqual(batch.Embeddings[1]));
            Assert.Equal(singles.Sum(result => result.PromptTokens), batch.PromptTokens);
            Assert.Equal(singles.Sum(result => result.TotalTokens), batch.TotalTokens);
            output.WriteLine($"Model={model.Id}; dimensions={batch.Embeddings[0].Length}; " +
                $"batch={batch.Embeddings.Count}; promptTokens={batch.PromptTokens}; totalTokens={batch.TotalTokens}");

            using var inferenceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var longText = string.Join(" ", Enumerable.Repeat("Generate an embedding for this sentence.", 64));
            var generation = Task.Run(() => embeddings.GenerateAsync(model.Id,
                Enumerable.Repeat(longText, 512).ToArray(), inferenceCts.Token), token);
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), token);
                Assert.False(generation.IsCompleted, "Cancellation must interrupt an active native batch.");
            }
            finally
            {
                await inferenceCts.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    generation.WaitAsync(TimeSpan.FromSeconds(15), token));
            }
            await embeddings.CloseModelAsync(model.Id, ct => model.UnloadAsync(ct), token)
                .WaitAsync(TimeSpan.FromSeconds(15), token);
            output.WriteLine("Active native batch canceled; model operation drained and model unloaded.");
        }
        finally
        {
            if (Directory.Exists(logsDir))
            {
                Directory.Delete(logsDir, recursive: true);
            }
        }
    }

    private static void ValidateResult(EmbeddingResult result, string modelId, int count)
    {
        Assert.Equal(modelId, result.Model);
        Assert.Equal(count, result.Embeddings.Count);
        var dimensions = result.Embeddings[0].Length;
        Assert.True(dimensions > 0);
        Assert.All(result.Embeddings, vector =>
        {
            Assert.Equal(dimensions, vector.Length);
            Assert.All(vector, value => Assert.True(float.IsFinite(value)));
        });
        Assert.True(result.PromptTokens >= 0);
        Assert.Equal(result.PromptTokens, result.TotalTokens);
    }
}

[CollectionDefinition(nameof(EmbeddingRuntimeCollection), DisableParallelization = true)]
public sealed class EmbeddingRuntimeCollection;

internal sealed class CachedEmbeddingModelFactAttribute : FactAttribute
{
    public CachedEmbeddingModelFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_EMBEDDING_MODEL")))
        {
            Skip = "Set FOUNDRYLOCAL_INTEGRATION_EMBEDDING_MODEL to an already-cached embedding variant ID.";
        }
    }
}
