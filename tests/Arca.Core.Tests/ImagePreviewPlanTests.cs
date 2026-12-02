using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public class ImagePreviewPlanTests
{
    private static string[] Names(int count) => Enumerable.Range(0, count).Select(i => "img" + i).ToArray();

    [Fact]
    public void Selected_image_in_the_first_page_keeps_its_place()
    {
        var names = Names(10);
        var (items, start) = ImagePreviewPlan.Select(names, names[4], 100);
        Assert.Equal(names, items);
        Assert.Equal(4, start);
    }

    [Fact]
    public void Selected_image_past_the_limit_replaces_the_last_and_comes_first()
    {
        var names = Names(150);
        var (items, start) = ImagePreviewPlan.Select(names, names[120], 100);
        Assert.Equal(100, items.Count);
        Assert.Equal(0, start);
        Assert.Same(names[120], items[0]);
        Assert.DoesNotContain(names[99], items);
    }

    [Fact]
    public void Selected_image_missing_from_a_short_list_is_added_first()
    {
        var names = Names(3);
        const string extra = "other";
        var (items, start) = ImagePreviewPlan.Select(names, extra, 100);
        Assert.Equal(4, items.Count);
        Assert.Equal(0, start);
        Assert.Equal(extra, items[0]);
    }

    [Theory]
    [InlineData(100, 100, 4096, null, null)]
    [InlineData(4096, 100, 4096, null, null)]
    [InlineData(8000, 4000, 4096, 4096, null)]
    [InlineData(4000, 8000, 4096, null, 4096)]
    [InlineData(5000, 5000, 4096, 4096, null)]
    [InlineData(0, 0, 4096, null, null)]
    public void Decode_size_sets_only_the_longer_side_and_never_enlarges(int w, int h, int limit, int? width, int? height)
        => Assert.Equal((width, height), ImagePreviewPlan.DecodeSize(w, h, limit));
}
