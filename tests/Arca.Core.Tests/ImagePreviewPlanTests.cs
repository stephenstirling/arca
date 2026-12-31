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
    [InlineData(100, 50, 900, 700, 100, 50)]      // smaller than the box: never enlarged
    [InlineData(4000, 3000, 900, 700, 900, 675)]
    [InlineData(3000, 4000, 900, 700, 525, 700)]
    [InlineData(50000, 10, 900, 700, 900, 1)]     // never less than one pixel
    public void A_picture_fits_its_box_and_keeps_its_proportions(int w, int h, int boxWidth, int boxHeight, int width, int height)
        => Assert.Equal((width, height), ImagePreviewPlan.Fit(w, h, boxWidth, boxHeight));

    [Theory]
    [InlineData(100, 0, 700, 0, 6)]
    [InlineData(100, 550, 700, 5, 12)]
    [InlineData(3, 0, 700, 0, 2)]
    [InlineData(100, 99999, 700, 99, 99)]         // scrolled past the end
    [InlineData(100, 0, 0, 0, -1)]                // not laid out yet
    [InlineData(0, 0, 700, 0, -1)]
    public void Only_side_pictures_in_view_are_loaded(int count, double offset, double height, int first, int last)
        => Assert.Equal((first, last), ImagePreviewPlan.Visible(count, 100, offset, height));
}
