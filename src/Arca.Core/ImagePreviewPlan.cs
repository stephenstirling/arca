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
    /// Which one decode size to ask for so the longer side is at most <paramref name="longestSide"/>. Setting only one of the
    /// two keeps the picture's proportions; setting both stretches it to a box. Null for both means decode at full size,
    /// because the picture is already small enough and must not be enlarged.
    /// </summary>
    public static (int? Width, int? Height) DecodeSize(int width, int height, int longestSide)
    {
        if (width <= 0 || height <= 0 || Math.Max(width, height) <= longestSide) return (null, null);
        return width >= height ? (longestSide, null) : (null, longestSide);
    }
}
