using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Arca.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace Arca;

/// <summary>One picture in the gallery: its name, and how to get its bytes (from Arca's preview cache, or from memory).</summary>
public sealed record GalleryPicture(string Name, Func<byte[]> Read);

/// <summary>
/// A safe, read-only gallery for pictures from an archive. They are decoded in a protected helper process
/// (<see cref="PictureDecoder"/>), never here. Deletes the preview cache folder, if there is one, when the window closes.
/// </summary>
public sealed class ImageGalleryWindow : Window
{
    private static PictureDecoder? _decoder;   // one for all galleries and the thumbnails, so its memory allowance covers them together
    private static int _open;
    private static DispatcherQueueTimer? _idle;   // ends a helper that was started ahead but not needed

    private readonly List<GalleryPicture> _pictures;
    private readonly List<(Button Button, Image Image)> _side = new();
    private readonly HashSet<int> _sideAsked = new();
    private readonly ScrollViewer _sideScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly CancellationTokenSource _closed = new();
    private CancellationTokenSource _showing = new();
    private readonly TextBlock _message = new();
    private readonly Image _preview = new();
    private readonly TextBlock _caption = new();
    private const int ThumbnailLongestSide = 144;

    private const double SideStep = 106, SideGap = 8;   // a side picture's height with its button, and the space between two

    private int _index;
    private (int Width, int Height) _madeFor;   // the box the shown picture was made for
    private bool _moving;

    internal static PictureDecoder Decoder => _decoder ??= new PictureDecoder(Environment.ProcessPath!);

    /// <summary>Starts the helper while the pictures are still being unpacked, so the first one doesn't wait for it.</summary>
    public static void Prepare()
    {
        Decoder.Warm();
        if (_idle is null)
        {
            _idle = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _idle.Interval = TimeSpan.FromMinutes(1);
            _idle.IsRepeating = false;
            _idle.Tick += (_, _) => EndHelperIfUnused();
        }
        _idle.Start();
    }

    /// <summary>Ends the helper when no gallery is using it.</summary>
    public static void EndHelperIfUnused()
    {
        if (_open == 0) _decoder?.Rest();
    }

    /// <param name="startIndex">Which picture to open on.</param>
    /// <param name="cacheFolder">Deleted when the window closes; null leaves the files alone.</param>
    /// <param name="like">The gallery is dark or light when this is, and changes with it.</param>
    public ImageGalleryWindow(IReadOnlyList<GalleryPicture> pictures, int startIndex, string? cacheFolder, FrameworkElement like)
    {
        if (pictures.Count == 0) throw new ArgumentException("At least one image is required.", nameof(pictures));
        _pictures = pictures.ToList();
        _open++;
        Closed += (_, _) =>
        {
            _closed.Cancel();
            _showing.Cancel();
            _pictures.Clear();
            _open--;
            EndHelperIfUnused();
            if (cacheFolder is not null) DeleteFolder(cacheFolder);
        };
        Title = "Image preview - Arca";
        AppWindow.Resize(new SizeInt32(1200, 820));
        // Building the window takes a moment, which the helper can use to make the first picture.
        startIndex = Math.Clamp(startIndex, 0, _pictures.Count - 1);
        var firstBox = Box();
        var started = Decoder.DecodeAsync(_pictures[startIndex].Read, firstBox.Width, firstBox.Height, PictureUse.Shown, _closed.Token);

        ExtendsContentIntoTitleBar = false;

        // From XAML, because only there does a colour follow the theme (and Windows' contrast themes).
        var root = (Grid)XamlReader.Load("<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource SolidBackgroundFillColorBaseBrush}'/>");
        (root.Padding, root.ColumnSpacing, root.RowSpacing) = (new Thickness(16), 16, 12);
        void FollowTheme(FrameworkElement sender, object? args)
        {
            root.RequestedTheme = like.ActualTheme;
            AppWindow.TitleBar.PreferredTheme = like.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        }
        FollowTheme(like, null);
        like.ActualThemeChanged += FollowTheme;
        Closed += (_, _) => like.ActualThemeChanged -= FollowTheme;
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

        _message.TextWrapping = TextWrapping.Wrap;
        _message.TextAlignment = TextAlignment.Center;
        _message.MaxWidth = 420;
        _message.HorizontalAlignment = HorizontalAlignment.Center;
        _message.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(_message, 1);
        root.Children.Add(_message);

        var thumbnails = new StackPanel { Spacing = SideGap };
        foreach (var picture in _pictures)
        {
            var image = new Image { Width = 144, Height = 96, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
            var button = new Button { Content = image, Height = SideStep, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4) };
            AutomationProperties.SetName(button, picture.Name);
            int at = _side.Count;
            button.Click += (_, _) => ShowImage(at);
            _side.Add((button, image));
            thumbnails.Children.Add(button);
        }
        _sideScroll.Content = thumbnails;
        _sideScroll.ViewChanged += (_, _) => LoadVisibleSide();
        _sideScroll.SizeChanged += (_, _) => LoadVisibleSide();
        Grid.SetRow(_sideScroll, 1);
        Grid.SetColumn(_sideScroll, 1);
        root.Children.Add(_sideScroll);

        Content = root;
        ShowImage(startIndex, started: started);

        // Made for the window's size: make it again when that has changed and settled.
        var settled = DispatcherQueue.CreateTimer();
        settled.Interval = TimeSpan.FromMilliseconds(200);
        settled.IsRepeating = false;
        settled.Tick += (_, _) => { if (!_closed.IsCancellationRequested && !_moving && _preview.Source is not null && Box() != _madeFor) ShowImage(_index, again: true); };
        root.SizeChanged += (_, _) => settled.Start();
    }

    /// <summary>The room for the picture, in screen pixels.</summary>
    private (int Width, int Height) Box()
    {
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var root = Content as Grid;
        double width = root?.ColumnDefinitions[0].ActualWidth ?? 0, height = root?.RowDefinitions[1].ActualHeight ?? 0;
        if (width <= 0 || height <= 0)
        {
            // Not laid out yet: work it out from the window, so the first picture needn't wait. 32: margins; 236: side pictures; 44: buttons.
            width = AppWindow.ClientSize.Width / scale - 32 - 236;
            height = AppWindow.ClientSize.Height / scale - 32 - 44;
        }
        return ((int)Math.Round(Math.Clamp(width * scale, 1, PictureDecoder.LargestAnswer)), (int)Math.Round(Math.Clamp(height * scale, 1, PictureDecoder.LargestAnswer)));
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);

    /// <param name="again">The same picture for a new window size: the old one stays until the new one is ready.</param>
    /// <param name="started">The decoding of this picture, when it has already begun.</param>
    private async void ShowImage(int index, bool again = false, Task<DecodedPicture>? started = null)
    {
        if (_pictures.Count == 0) return;
        _index = (index % _pictures.Count + _pictures.Count) % _pictures.Count;
        _showing.Cancel();
        _showing = new CancellationTokenSource();
        var token = _showing.Token;
        var picture = _pictures[_index];
        var caption = $"{picture.Name}   ·   {_index + 1} of {_pictures.Count}";
        _caption.Text = caption;
        _message.Text = "";
        if (!again) _preview.Source = null;
        var box = _madeFor = Box();
        _moving = false;

        try
        {
            var decoding = started ?? Decoder.DecodeAsync(picture.Read, box.Width, box.Height, PictureUse.Shown, token);
            if (!again && await Task.WhenAny(decoding, Task.Delay(600, token)) != decoding && !token.IsCancellationRequested) _message.Text = "Opening…";
            var decoded = await decoding;
            if (token.IsCancellationRequested) return;
            _message.Text = "";
            if (decoded.Status != PictureStatus.Ok)
            {
                _caption.Text = $"{caption}   ·   can't be shown";
                _message.Text = Explain(decoded.Status);
                return;
            }
            await PutAsync(_preview, decoded, token);

            _moving = decoded.NextFrameMs > 0;
            while (decoded.NextFrameMs > 0)
            {
                await Task.Delay(decoded.NextFrameMs, token);
                decoded = await Decoder.NextFrameAsync(token);
                // Another picture may have made the helper start afresh: begin this one again.
                if (decoded.Status != PictureStatus.Ok) decoded = await Decoder.DecodeAsync(picture.Read, box.Width, box.Height, PictureUse.Shown, token);
                if (decoded.Status != PictureStatus.Ok) return;   // keep the last frame
                await PutAsync(_preview, decoded, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) _message.Text = Explain(PictureStatus.Unreadable);
        }
    }

    private static string Explain(PictureStatus status) => status switch
    {
        PictureStatus.TooDemanding => "Arca didn't open this picture, because it would take too much memory. You can still see the others.",
        PictureStatus.TooSlow => "This picture took too long to open. Your PC may be busy: go to another picture and come back to try again.",
        PictureStatus.Unavailable => "Arca couldn't start the part of itself that opens pictures. Close this window and try again.",
        _ => "This picture can't be shown. It is damaged, or a type Windows can't open. You can still see the others.",
    };

    /// <summary>Loads the side pictures that can be seen now, each once.</summary>
    private void LoadVisibleSide()
    {
        if (_closed.IsCancellationRequested) return;
        var (first, last) = ImagePreviewPlan.Visible(_side.Count, SideStep + SideGap, _sideScroll.VerticalOffset, _sideScroll.ViewportHeight);
        for (int i = first; i <= last; i++)
            if (_sideAsked.Add(i)) _ = LoadSideAsync(i);
    }

    private bool IsSideVisible(int index)
    {
        var (first, last) = ImagePreviewPlan.Visible(_side.Count, SideStep + SideGap, _sideScroll.VerticalOffset, _sideScroll.ViewportHeight);
        return index >= first && index <= last;
    }

    private async Task LoadSideAsync(int index)
    {
        // Left behind by scrolling before its turn came: not needed now, and asked for again when it is back in view.
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        void Check(object? sender, ScrollViewerViewChangedEventArgs e) { if (!IsSideVisible(index)) gone.Cancel(); }
        _sideScroll.ViewChanged += Check;
        try
        {
            var decoded = await Decoder.DecodeAsync(_pictures[index].Read, ThumbnailLongestSide, ThumbnailLongestSide, PictureUse.Side, gone.Token);
            if (decoded.Status == PictureStatus.Ok) await PutAsync(_side[index].Image, decoded, _closed.Token);
            else
                _side[index].Button.Content = new TextBlock { Text = "No preview", FontSize = 12, TextWrapping = TextWrapping.Wrap };
        }
        catch (OperationCanceledException) { _sideAsked.Remove(index); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* a missing side picture is no reason to stop */ }
        finally { _sideScroll.ViewChanged -= Check; }
    }

    private static async Task PutAsync(Image target, DecodedPicture picture, CancellationToken token)
    {
        using var bitmap = await Task.Run(() => SoftwareBitmap.CreateCopyFromBuffer(
            picture.Pixels!.AsBuffer(), BitmapPixelFormat.Bgra8, picture.Width, picture.Height, BitmapAlphaMode.Premultiplied), token);
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bitmap);
        if (token.IsCancellationRequested) { source.Dispose(); return; }
        var old = target.Source as SoftwareBitmapSource;
        target.Source = source;
        old?.Dispose();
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
