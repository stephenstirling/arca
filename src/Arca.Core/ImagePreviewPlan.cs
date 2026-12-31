namespace Arca.Core;

/// <summary>Pure decisions behind the image gallery, kept out of the window so they can be tested.</summary>
public static class ImagePreviewPlan
{
    /// <summary>
    /// At most <paramref name="max"/> items, in order, always including <paramref name="selected"/>. When the selected
    /// item is past the limit it replaces the last one. <c>StartIndex</c> is where <paramref name="selected"/> sits.
    /// </summary>
    public static (List<T> Items, int StartIndex) Select<T>(IEnumerable<T> candidates, T selected, int max) where T : class
    {
        var items = candidates.Take(max).ToList();
        var at = items.IndexOf(selected);
        if (at >= 0) return (items, at);
        if (items.Count >= max && items.Count > 0) items.RemoveAt(items.Count - 1);
        items.Insert(0, selected);
        return (items, 0);
    }

    /// <summary>
    /// Which of <paramref name="count"/> equal rows, each <paramref name="step"/> high, are at least partly in view.
    /// <c>Last</c> is before <c>First</c> when there are none.
    /// </summary>
    public static (int First, int Last) Visible(int count, double step, double offset, double height)
    {
        if (count <= 0 || height <= 0) return (0, -1);
        int first = Math.Clamp((int)Math.Floor(offset / step), 0, count - 1);
        int last = Math.Clamp((int)Math.Ceiling((offset + height) / step) - 1, first, count - 1);
        return (first, last);
    }

    /// <summary>The size at which a picture fits a box with its proportions kept. A smaller picture keeps its own size.</summary>
    public static (int Width, int Height) Fit(int width, int height, int boxWidth, int boxHeight)
    {
        double scale = Math.Min((double)boxWidth / width, (double)boxHeight / height);
        if (scale >= 1) return (width, height);
        return (Math.Clamp((int)Math.Round(width * scale), 1, boxWidth), Math.Clamp((int)Math.Round(height * scale), 1, boxHeight));
    }
}
