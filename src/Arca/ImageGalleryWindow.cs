using Arca.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace Arca;

/// <summary>
/// A safe, read-only gallery for image files extracted from an archive into Arca's private preview cache.
/// Deletes that cache folder when the window closes.
/// </summary>
public sealed class ImageGalleryWindow : Window
{
    private readonly List<string> _files;
    private readonly Image _preview = new();
    private readonly TextBlock _caption = new();
    private const int PictureLongestSide = 4096;
    private const int ThumbnailLongestSide = 144;

    private int _index;
    private int _shown;   // bumped on every ShowImage so a slow decode can't overwrite a newer pick

    /// <param name="startIndex">Which file to open on.</param>
    /// <param name="cacheFolder">Deleted when the window closes; null leaves the files alone.</param>
    public ImageGalleryWindow(IReadOnlyList<string> files, int startIndex, string? cacheFolder)
    {
        if (files.Count == 0) throw new ArgumentException("At least one image is required.", nameof(files));
        _files = files.ToList();
        if (cacheFolder is not null) Closed += (_, _) => DeleteFolder(cacheFolder);
        Title = "Image preview - Arca";
        ExtendsContentIntoTitleBar = false;

        var root = new Grid { Margin = new Thickness(16), ColumnSpacing = 16, RowSpacing = 12 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });

        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _caption.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(_caption);
        var previous = new Button { Content = "Previous" };
        previous.Click += (_, _) => ShowImage(_index - 1);
        Grid.SetColumn(previous, 1);
        header.Children.Add(previous);
        var next = new Button { Content = "Next" };
        next.Click += (_, _) => ShowImage(_index + 1);
        Grid.SetColumn(next, 2);
        header.Children.Add(next);
        Grid.SetRow(header, 0);
        Grid.SetColumnSpan(header, 2);
        root.Children.Add(header);

        AutomationProperties.SetName(_preview, "Selected image");
        _preview.Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform;
        _preview.HorizontalAlignment = HorizontalAlignment.Stretch;
        _preview.VerticalAlignment = VerticalAlignment.Stretch;
        Grid.SetRow(_preview, 1);
        Grid.SetColumn(_preview, 0);
        root.Children.Add(_preview);

        var thumbnails = new StackPanel { Spacing = 8 };
        foreach (var path in _files)
        {
            var image = new Image { Width = 144, Height = 96, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
            var button = new Button { Content = image, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4) };
            AutomationProperties.SetName(button, Path.GetFileName(path));
            _ = LoadAsync(image, path, ThumbnailLongestSide, onFailed: null);
            var selectedPath = path;
            button.Click += (_, _) => ShowImage(_files.IndexOf(selectedPath));
            thumbnails.Children.Add(button);
        }
        var scroll = new ScrollViewer { Content = thumbnails, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1);
        Grid.SetColumn(scroll, 1);
        root.Children.Add(scroll);

        Content = root;
        AppWindow.Resize(new SizeInt32(1200, 820));
        ShowImage(startIndex);
    }

    private void ShowImage(int index)
    {
        if (_files.Count == 0) return;
        _index = (index % _files.Count + _files.Count) % _files.Count;
        var shown = ++_shown;
        var name = Path.GetFileName(_files[_index]);
        var position = $"{_index + 1} of {_files.Count}";
        _caption.Text = $"{name}   ·   {position}";
        _preview.Source = null;
        _ = LoadAsync(_preview, _files[_index], PictureLongestSide,
            onFailed: () => { if (shown == _shown) _caption.Text = $"{name}   ·   {position}   ·   can't be shown"; },
            isCurrent: () => shown == _shown);
    }

    /// <summary>
    /// Decodes <paramref name="path"/> into <paramref name="target"/> with its longer side capped. The size is read first and
    /// only one decode dimension is set: setting both would stretch the picture to a square and enlarge small ones.
    /// </summary>
    private static async Task LoadAsync(Image target, string path, int longestSide, Action? onFailed, Func<bool>? isCurrent = null)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (isCurrent is not null && !isCurrent()) return;

            var (width, height) = ImagePreviewPlan.DecodeSize((int)decoder.PixelWidth, (int)decoder.PixelHeight, longestSide);
            var bitmap = new BitmapImage();
            if (width is { } w) bitmap.DecodePixelWidth = w;
            if (height is { } h) bitmap.DecodePixelHeight = h;
            bitmap.ImageFailed += (_, _) => onFailed?.Invoke();
            bitmap.UriSource = new Uri(path);
            target.Source = bitmap;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Windows has no decoder for this file (WebP without its codec, a damaged file) or it can't be read.
            onFailed?.Invoke();
        }
    }

    private static void DeleteFolder(string folder)
    {
        _ = Task.Run(() =>
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* still open somewhere: the startup cleanup removes it later */ }
        });
    }
}
