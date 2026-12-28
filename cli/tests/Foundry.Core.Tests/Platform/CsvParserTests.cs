// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform;

namespace Foundry.Core.Tests.Platform;

public class CsvParserTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Parse_Empty_ReturnsNoRows()
    {
        Assert.Empty(CsvParser.Parse(""));
        Assert.Empty(CsvParser.Parse("   \r\n"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Parse_SimpleHeaderAndRow_SplitsByComma()
    {
        var rows = CsvParser.Parse("Name,NumberOfCores\r\nIntel(R) Core,8\r\n");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "Name", "NumberOfCores" }, rows[0]);
        Assert.Equal(new[] { "Intel(R) Core", "8" }, rows[1]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Parse_QuotedFields_HandlesEmbeddedCommas()
    {
        var rows = CsvParser.Parse("\"Hello, World\",42\r\n");

        Assert.Single(rows);
        Assert.Equal(new[] { "Hello, World", "42" }, rows[0]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Parse_QuotedFields_HandlesEscapedDoubleQuote()
    {
        var rows = CsvParser.Parse("\"Intel(R) \"\"Core\"\" CPU\",16\r\n");

        Assert.Single(rows);
        Assert.Equal("Intel(R) \"Core\" CPU", rows[0][0]);
        Assert.Equal("16", rows[0][1]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Parse_TrailingEmptyField_PreservesIt()
    {
        var rows = CsvParser.Parse("a,b,\r\n");
        Assert.Equal(new[] { "a", "b", "" }, rows[0]);
    }
}
