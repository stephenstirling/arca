using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace Arca;

/// <summary>A safe, read-only gallery for image files extracted from an archive into Arca's private preview cache.</summary>
public sealed class ImageGalleryWindow : Window
{
    private readonly List<string> _files;
    private readonly Image _preview = new();
    private readonly TextBlock _caption = new();
    private int _index;

    public ImageGalleryWindow(IReadOnlyList<string> files)
    {
        if (files.Count == 0) throw new ArgumentException("At least one image is required.", nameof(files));
        _files = files.ToList();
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

        _preview.Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform;
        _preview.HorizontalAlignment = HorizontalAlignment.Stretch;
        _preview.VerticalAlignment = VerticalAlignment.Stretch;
        Grid.SetRow(_preview, 1);
        Grid.SetColumn(_preview, 0);
        root.Children.Add(_preview);

        var thumbnails = new StackPanel { Spacing = 8 };
        foreach (var path in _files)
        {
            var thumbnail = new BitmapImage { DecodePixelWidth = 144, DecodePixelHeight = 144 };
            thumbnail.UriSource = new Uri(path, UriKind.Absolute);
            var image = new Image { Source = thumbnail, Width = 144, Height = 96, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
            var button = new Button { Content = image, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4) };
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
        ShowImage(0);
    }

    private void ShowImage(int index)
    {
        if (_files.Count == 0) return;
        _index = (index + _files.Count) % _files.Count;
        var bitmap = new BitmapImage { DecodePixelWidth = 4096, DecodePixelHeight = 4096 };
        bitmap.UriSource = new Uri(_files[_index], UriKind.Absolute);
        _preview.Source = bitmap;
        _caption.Text = $"{Path.GetFileName(_files[_index])}   ·   {_index + 1} of {_files.Count}";
    }
}
