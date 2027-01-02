using System.Runtime.InteropServices.WindowsRuntime;
using Arca.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace Arca;

/// <summary>The Medium and Large thumbnail views of the file list. The loading itself is <see cref="ThumbnailLoader"/>.</summary>
public sealed partial class MainWindow
{
    private const int MediumTile = 112, LargeTile = 192;

    /// <summary>Null until a thumbnail view is first used.</summary>
    private ThumbnailLoader? _thumbs;
    private DispatcherQueueTimer? _look;
    private ScrollViewer? _thumbScroll;
    private readonly Dictionary<string, EntryRow> _rowOf = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<EntryRow> _dressed = new();   // rows holding a picture, or shown as loading
    private bool _suggesting;

    private bool ShowsThumbnails => _settings.View != "Details";

    /// <summary>The list in use: rows with details, or tiles.</summary>
    private ListViewBase FileList => ShowsThumbnails ? ThumbGrid : EntryList;

    private void ViewMode_Click(object sender, RoutedEventArgs e)
    {
        var view = (sender as FrameworkElement)?.Tag as string ?? "Details";
        if (view == _settings.View) { ApplyView(view); return; }   // a second click must not switch the button off
        var selected = SelectedNodes().ToHashSet();
        ApplyView(view);
        SettingsStore.Save(_settings);
        foreach (var row in _rows.Where(r => r.Node is not null && selected.Contains(r.Node))) FileList.SelectedItems.Add(row);
        if (FileList.SelectedItem is { } first) FileList.ScrollIntoView(first);
        RowsChanged();
    }

    private void ApplyView(string view)
    {
        _settings.View = view is "Medium" or "Large" ? view : "Details";
        ViewDetailsItem.IsChecked = !ShowsThumbnails;
        DetailsToggle.IsChecked = !ShowsThumbnails;
        ViewMediumItem.IsChecked = _settings.View == "Medium";
        MediumToggle.IsChecked = _settings.View == "Medium";
        ViewLargeItem.IsChecked = _settings.View == "Large";
        LargeToggle.IsChecked = _settings.View == "Large";

        if (ShowsThumbnails && _thumbs is null) StartThumbnails();
        DetailsPane.Visibility = ShowsThumbnails ? Visibility.Collapsed : Visibility.Visible;
        // Only the list in use has the rows, so the other costs nothing.
        EntryList.ItemsSource = ShowsThumbnails ? null : _rows;
        ThumbGrid.Visibility = ShowsThumbnails ? Visibility.Visible : Visibility.Collapsed;
        ThumbGrid.ItemsSource = ShowsThumbnails ? _rows : null;
        SizeTiles();
    }

    private void StartThumbnails()
    {
        _thumbs = new ThumbnailLoader(() => ImageGalleryWindow.Decoder);
        _thumbs.Changed += path => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => ThumbnailChanged(path));
        _thumbs.Open(_listing);
        if (_busy) _ = _thumbs.PauseAsync();
        else _thumbs.Resume(_password);

        _look = DispatcherQueue.CreateTimer();
        _look.Interval = TimeSpan.FromMilliseconds(50);
        _look.IsRepeating = false;
        _look.Tick += (_, _) => Look();
        ThumbGrid.Loaded += (_, _) =>
        {
            SizeTiles();
            if (_thumbScroll is null && FindScroll(ThumbGrid) is { } scroll)
            {
                _thumbScroll = scroll;
                scroll.ViewChanged += (_, _) => LookSoon();
            }
            LookSoon();
        };
        ThumbGrid.SizeChanged += (_, _) => LookSoon();
        ThumbGrid.ContainerContentChanging += (_, _) => LookSoon();   // tiles are laid out a few at a time
    }

    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as ScrollViewer ?? FindScroll(child)) is { } found) return found;
        }
        return null;
    }

    private void SizeTiles()
    {
        if (ThumbGrid.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        int tile = _settings.View == "Large" ? LargeTile : MediumTile;
        panel.ItemWidth = tile + 24;
        panel.ItemHeight = tile + 60;   // the picture, two lines of name, and the space around them
        // One size for both views, so switching between them needs nothing to be read again.
        if (_thumbs is not null) _thumbs.Size = (int)Math.Ceiling(LargeTile * (Root.XamlRoot?.RasterizationScale ?? 1));
    }

    /// <summary>Called whenever the list shows something else.</summary>
    private void RowsChanged()
    {
        Undress(_dressed.ToList());
        _rowOf.Clear();
        SuggestThumbnails();
        if (_thumbs is null) return;
        if (!ShowsThumbnails)
        {
            _thumbs.Show([]);
            ThumbnailChanged(null);
            return;
        }
        foreach (var row in _rows)
            if (row.Node is { IsFolder: false } node && IsPreviewableImage(node.Name)) _rowOf.TryAdd(node.FullPath, row);
        _thumbs.Show(_rows.Select(r => r.Node).ToList());
        LookSoon();
    }

    /// <summary>Soon, not at once: scrolling comes in many small steps, and the tiles must be laid out first.</summary>
    private void LookSoon()
    {
        if (_look is { IsRunning: false } && ShowsThumbnails) _look.Start();
    }

    /// <summary>Tells the loader what is in view, and gives the tiles there what is ready.</summary>
    private void Look()
    {
        if (_thumbs is null || !ShowsThumbnails || _listing is null || ThumbGrid.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        if (panel.ItemWidth is double.NaN) SizeTiles();
        int first = panel.FirstVisibleIndex, last = panel.LastVisibleIndex;
        if (first < 0 || last < 0) return;
        int perRow = Math.Max(1, (int)(panel.ActualWidth / panel.ItemWidth));
        _thumbs.Look(first, last, perRow);

        int from = Math.Max(0, first - perRow), to = Math.Min(_rows.Count - 1, last + perRow);
        var near = new HashSet<EntryRow>();
        for (int i = from; i <= to; i++) near.Add(_rows[i]);
        Undress(_dressed.Where(r => !near.Contains(r)).ToList());
        foreach (var row in near) Dress(row);
        ThumbnailChanged(null);
    }

    private void ThumbnailChanged(string? path)
    {
        if (_thumbs is null) return;
        if (path is not null)
        {
            if (_rowOf.TryGetValue(path, out var row) && _dressed.Contains(row)) Dress(row);
            if (_thumbs.Progress is null) return;
        }

        var progress = ShowsThumbnails ? _thumbs.Progress : null;
        bool working = progress is not null || ShowsThumbnails && !_busy && _thumbs.IsWorking;
        ThumbProgress.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        ThumbProgressBar.Visibility = ThumbStopButton.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
        ThumbProgressText.Text = progress is { } p ? $"Making thumbnails: {p.Done:N0} of {p.Total:N0}" : "Loading thumbnails…";
        if (progress is { } bar) (ThumbProgressBar.Maximum, ThumbProgressBar.Value) = (Math.Max(1, bar.Total), bar.Done);

        if (path is null)
        {
            foreach (var row in _dressed.ToList()) Dress(row);
            OfferLongPass(ShowsThumbnails && _thumbs.AskFirst);
        }
    }

    /// <summary>Gives a tile its picture, or the mark that says why it has none.</summary>
    private void Dress(EntryRow row)
    {
        if (row.Node is not { IsFolder: false } node || !_rowOf.ContainsKey(node.FullPath)) return;
        _dressed.Add(row);
        var thumb = _thumbs!.Get(node.FullPath);
        switch (thumb?.State)
        {
            case ThumbnailState.Ready:
                if (row.Thumb is null) _ = GivePictureAsync(row, thumb);
                break;
            case ThumbnailState.Damaged: row.ShowThumb(null, note: "Damaged picture", badge: "\uE783"); break;
            case ThumbnailState.Locked: row.ShowThumb(null, note: "Locked", badge: "\uE72E"); break;
            case ThumbnailState.TooBig: row.ShowThumb(null, note: "Too big to preview", badge: "\uE738"); break;
            case ThumbnailState.NoPreview or ThumbnailState.Later: row.ShowThumb(null); break;
            default: if (row.Thumb is null) row.ShowThumb(null, loading: _thumbs.WillLoad); break;
        }
    }

    private async Task GivePictureAsync(EntryRow row, Thumbnail thumb)
    {
        try
        {
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(thumb.Pixels!.AsBuffer(), BitmapPixelFormat.Bgra8, thumb.Width, thumb.Height, BitmapAlphaMode.Premultiplied);
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            if (_dressed.Contains(row) && row.Thumb is null) row.ShowThumb(source);
            else source.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* the window is closing, or the graphics driver was reset: an icon will do */ }
    }

    /// <summary>Takes the pictures off tiles that have gone out of view, so their memory is free at once.</summary>
    private void Undress(List<EntryRow> rows)
    {
        foreach (var row in rows)
        {
            var old = row.Thumb as SoftwareBitmapSource;
            row.ShowThumb(null);
            old?.Dispose();
            _dressed.Remove(row);
        }
    }

    // ---------- The line above the list ----------

    private void SuggestThumbnails()
    {
        _suggesting = false;
        if (!ShowsThumbnails && _settings.SuggestThumbnails && _listing is not null && FindBox.Text.Trim().Length == 0)
        {
            int files = 0, pictures = 0;
            foreach (var row in _rows)
            {
                if (row.Node is not { IsFolder: false } node) continue;
                files++;
                if (ThumbnailPlan.IsPicture(node.Name) || ThumbnailPlan.NeedsWindowsExtension(node.Name)) pictures++;
            }
            _suggesting = ThumbnailPlan.IsMostlyPictures(pictures, files);
        }
        if (_suggesting) ShowThumbBar("This folder is mostly pictures.", "Show thumbnails", "Don't suggest this again");
        else ThumbBar.IsOpen = false;
    }

    private void OfferLongPass(bool offer)
    {
        if (_suggesting) return;
        if (offer && !_offerClosed)
            ShowThumbBar($"Thumbnails need {ArchiveService.FormatBytes(_thumbs!.BytesToRead)} of this solid archive to be unpacked first. That could take about {SecondsFor(_thumbs.BytesToRead)} seconds.", "Load thumbnails", "Close");
        else ThumbBar.IsOpen = false;
        if (!offer) _offerClosed = false;
    }

    private bool _offerClosed;

    /// <summary>A rough guess, at 20 MB a second: 7z archives of photos unpack at about that speed.</summary>
    private static long SecondsFor(long bytes) => Math.Max(5, (long)Math.Round(bytes / 20e6 / 5) * 5);

    private void ShowThumbBar(string text, string action, string close)
    {
        ThumbBar.Message = text;
        ThumbBarButton.Content = action;
        ToolTipService.SetToolTip(ThumbBar, null);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(ThumbBar, close);
        ThumbBar.IsOpen = true;
    }

    private void ThumbBarButton_Click(object sender, RoutedEventArgs e)
    {
        ThumbBar.IsOpen = false;
        if (_suggesting) ViewMode_Click(MediumToggle, e);
        else _thumbs?.Allow();
    }

    private void ThumbBar_CloseButtonClick(InfoBar sender, object args)
    {
        if (!_suggesting)
        {
            _offerClosed = true;
            return;
        }
        _settings.SuggestThumbnails = false;
        SettingsStore.Save(_settings);
    }

    private void ThumbStop_Click(object sender, RoutedEventArgs e) => _thumbs?.StopPass();

    private static async Task<bool> CanOpenAsync(string name)
    {
        try { return await ImageGalleryWindow.Decoder.CanOpenAsync(name); }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { return false; }
    }
}
