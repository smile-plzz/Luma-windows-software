using Luma.Core;
using Xunit;

namespace Luma.Tests;

public class SearchSuggestionsTests
{
    private static readonly SearchVocabulary Names = new(["beach", "Family Trip"], ["New York", "Dhaka"], ["Trips"]);

    private static string? First(string text) => SearchSuggestions.For(text, Names).FirstOrDefault()?.Search;

    [Theory]
    [InlineData("bea", "tag:beach ")]
    [InlineData("new yo", "location:\"New York\" ")]
    [InlineData("sunset dha", "sunset location:Dhaka ")]
    [InlineData("tag:fam", "tag:\"Family Trip\" ")]
    [InlineData("2024", "year:2024 ")]
    [InlineData("starred", "is:fav ")]
    [InlineData("heic", "ext:heic ")]
    public void PlainWordsBecomeFilters(string typed, string expected) => Assert.Equal(expected, First(typed));

    [Theory]
    [InlineData("")]
    [InlineData("beach ")]
    [InlineData("is:fav")]
    [InlineData("zzzz")]
    public void NothingToSuggest(string typed) => Assert.Empty(SearchSuggestions.For(typed, Names));

    [Fact]
    public void PaletteNeedsEveryWordAndPrefersTheStart()
    {
        Assert.Null(PaletteSearch.Score("New album", "album zebra"));
        Assert.True(PaletteSearch.Score("Settings", "set") < PaletteSearch.Score("Open settings", "set"));
        Assert.True(PaletteSearch.Score("Open settings", "set") < PaletteSearch.Score("Reset filters", "set"));
    }
}
