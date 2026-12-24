using Foundry.Cli.Commands.Models;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Models;

[Trait("Category", "Unit")]
public sealed class ModelDisplayTests
{
    [Theory]
    [InlineData(false, "Public")]
    [InlineData(false, "Local")]
    [InlineData(true, "Public")]
    [InlineData(true, "Local")]
    public void ColumnsFor_IncludesSource(bool verbose, string source)
    {
        var item = new ModelListItem
        {
            Alias = "model", Id = "model-id", DisplayName = "Model", Source = source,
        };

        var column = Assert.Single(ModelDisplay.ColumnsFor(verbose), column => column.Header == "Source");

        Assert.Equal(source, column.Accessor(item));
    }

    [Theory]
    [InlineData(false, "Public", "Local", "model")]
    [InlineData(true, "Public", "Local", "model")]
    public void GroupedVariantColumnsFor_GroupsByAliasAndSource(
        bool verbose, string firstSource, string secondSource, string secondAlias)
    {
        var rows = ModelDisplay.GroupForDisplay(new[]
        {
            Variant("model", "first", firstSource),
            Variant("model", "second", firstSource),
            Variant(secondAlias, "third", secondSource),
            Variant(secondAlias, "fourth", secondSource),
        });

        var column = Assert.Single(ModelDisplay.GroupedVariantColumnsFor(verbose), column => column.Header == "Source");

        Assert.Equal(new[] { firstSource, string.Empty, secondSource, string.Empty }, rows.Select(column.Accessor));
        Assert.Equal(new[] { true, false, true, false }, rows.Select(row => row.IsFirstInGroup));
    }

    [Theory]
    [InlineData("Public", null)]
    [InlineData("Local", "C:\\models\\registered")]
    [InlineData("Local", null)]
    [InlineData("Local", " ")]
    [InlineData("Public", "C:\\models\\public")]
    public void SummaryRows_IncludesSourceAndOnlyRegisteredLocalPath(string source, string? modelPath)
    {
        var detail = new ModelDetail
        {
            Alias = "model", Id = "model-id", DisplayName = "Model", Source = source, ModelPath = modelPath,
        };

        var rows = ModelDisplay.SummaryRows(detail).ToDictionary(row => row.Key, row => row.Value);

        Assert.Equal(source, rows["Source"]);
        if (source == "Local" && !string.IsNullOrWhiteSpace(modelPath))
        {
            Assert.Equal(modelPath, rows["Model Path"]);
        }
        else
        {
            Assert.False(rows.ContainsKey("Model Path"));
        }
    }

    private static ModelVariantRow Variant(string alias, string id, string source) => new()
    {
        Alias = alias, VariantId = id, VariantName = id, Source = source,
    };
}