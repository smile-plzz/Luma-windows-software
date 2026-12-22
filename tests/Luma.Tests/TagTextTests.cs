using Luma.Core;
using Xunit;

namespace Luma.Tests;

public class TagTextTests
{
    [Fact]
    public void SplitKeepsSpacesInsideTagsAndDropsRepeats() =>
        Assert.Equal(["Family Trip", "beach"], TagText.Split(" Family Trip; beach,, family trip "));

    [Fact]
    public void EditAddsAndRemovesWithoutTouchingOtherTags() =>
        Assert.Equal("beach, Sunset", TagText.Edit("Family Trip, beach", ["Sunset", "BEACH"], ["family trip"]));

    [Fact]
    public void MissingTagsAreEmpty() => Assert.Empty(TagText.Split(null));
}
