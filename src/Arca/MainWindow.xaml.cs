using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Arca.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Arca;

public sealed partial class MainWindow : Window
{
    /// <summary>Files "View" refuses to open from inside an archive: they would run code rather than show content.</summary>
    private static readonly HashSet<string> Runnable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp",
        ".scr", ".pif", ".lnk", ".hta", ".cpl", ".jar", ".reg", ".url", ".appref-ms", ".application", ".msix", ".appx",
        ".appxbundle", ".msixbundle", ".dll", ".sys", ".inf", ".chm", ".iso", ".vhd", ".vhdx",
    };

    private readonly ObservableCollection<EntryRow> _rows = new();
    private readonly ArcaSettings _settings = SettingsStore.Load();
    private ArchiveListing? _listing;
    private ArchiveNode? _root;
    private ArchiveNode? _current;
    private string? _password;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _draggingOut;
    private string _sortBy = "Name";
    private bool _sortDescending;
    private readonly TaskbarProgress _taskbar;
    private readonly List<EditWatch> _edits = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _editTimer;
    private bool _closeConfirmed;

    /// <summary>A file opened with View, watched so changes saved in its app can go back into the archive.</summary>
    private sealed record EditWatch(EditedFile File, FileSystemWatcher Watcher);

    public MainWindow()
    {
        InitializeComponent();
        Title = "Arca";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Arca.ico")); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        ResizeForDpi(1180, 760);
        _taskbar = new TaskbarProgress(WindowNative.GetWindowHandle(this));

        Root.ActualThemeChanged += (_, _) => UpdateThemeChrome();
        ApplyTheme(_settings.Theme);
        SmartFolderItem.IsChecked = _settings.SmartFolder;
        KeepMarkItem.IsChecked = _settings.KeepInternetMark;
        ExplorerMenuItem.IsChecked = _settings.ExplorerMenu && !AppBuild.IsTestBuild;
        ExplorerMenuItem.IsEnabled = DefaultAppsItem.IsEnabled = !AppBuild.IsTestBuild;
        // As wide as the window, so that a long name is shortened instead of pushing the other columns out of it.
        DetailsPane.SizeChanged += (_, e) => DetailsTable.Width = Math.Max(DetailsTable.MinWidth, e.NewSize.Width);
        ArchiveIndexer.RefreshInBackgroundIfDue(_settings);
        UpdateHeaders();
        ApplyView(_settings.View);
        ShowArchive(null);

        // Closing with edits not yet saved into the archive asks first, like an editor would. Integra's --quit closes
        // the window the same way, so an update waits for that answer rather than throwing the changes away.
        AppWindow.Closing += async (_, e) =>
        {
            if (_closeConfirmed || !_edits.Any(x => x.File.HasChanged())) return;
            e.Cancel = true;
            if (!await SettleEditsAsync()) return;
            _closeConfirmed = true;
            Close();
        };
        Closed += (_, _) =>
        {
            _cts?.Cancel();   // closing the window (or Integra's --quit) stops a running job
            _thumbs?.Open(null);
            StopWatchingEdits(null);
            _taskbar.Dispose();
        };
        _ = Task.Run(CleanOldViewFiles);
        _ = Task.Run(CleanOldDragFiles);
    }

    // ---------- Opening and showing an archive ----------

    /// <summary>Reads the archive's contents and shows them. Nothing is extracted.</summary>
    /// <param name="password">Already known (just used to create the archive): opens without asking.</param>
    /// <summary>
    /// Files dropped onto an archive in File Explorer: opens it and adds them at its top level, with the same password,
    /// replace and progress handling as adding from inside Arca.
    /// </summary>
    public async Task AddDroppedAsync(string archive, IReadOnlyList<string> paths)
    {
        await LoadAsync(archive);
        if (_listing is null) return;
        if (paths.Count == 0)
        {
            ShowMessage(InfoBarSeverity.Informational, "Nothing to add", "The dropped files couldn't be found any more.");
            return;
        }
        await AddToArchiveAsync(paths);
    }

    public async Task LoadAsync(string path, string? password = null)
    {
        if (_busy) return;
        if (_listing is { } open && !SamePath(open.ArchivePath, path) && !await SettleEditsAsync()) return;
        HideMessage();
        bool wrong = false;
        while (true)
        {
            SetBusy("Reading " + Path.GetFileName(path) + "…");
            try
            {
                var listing = await Task.Run(() => ArchiveService.List(path, password));
                ShowArchive(listing);
                _password = password;
                if (listing.Warnings.Count > 0)
                    ShowMessage(InfoBarSeverity.Warning, "Check this archive before extracting", string.Join("\n", listing.Warnings.Select(w => w.Message)));
                return;
            }
            catch (PasswordRequiredException ex)
            {
                // Its file names are encrypted too, so even the list needs the password.
                wrong = ex.WrongPassword;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Damaged or hostile archives can fail in many ways; all of them end up as a plain message.
                ShowMessage(InfoBarSeverity.Error, "Couldn't open " + Path.GetFileName(path), ex.Message);
                return;
            }
            finally
            {
                SetBusy(null);
            }

            password = await AskPasswordAsync(
                wrong ? "That password is wrong" : "This archive is password-protected",
                wrong ? "Try again. Passwords are case-sensitive." : "Its file names are hidden too, so Arca needs the password to show what's inside.");
            if (password is null) return;
        }
    }

    private void ShowArchive(ArchiveListing? listing)
    {
        StopWatchingEdits(listing?.ArchivePath);
        _listing = listing;
        _password = null;
        _thumbs?.Open(listing);
        if (listing is null) ImageGalleryWindow.EndHelperIfUnused();
        _root = listing is null ? null : ArchiveTree.Build(listing.Entries);
        _current = _root;
        FindBox.Text = "";

        EmptyPanel.Visibility = listing is null ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Text = listing is null ? "Arca" : Path.GetFileName(listing.ArchivePath) + " - Arca";
        Title = TitleText.Text;
        PathIcon.Source = listing is null ? null : ShellInfo.Icon(listing.ArchivePath, folder: false);
        UpdateCommands();
        Refresh();
    }

    /// <summary>Fills the list with the current folder (or the search results), sorted.</summary>
    private void Refresh(ArchiveNode? select = null)
    {
        _rows.Clear();
        if (_listing is null || _root is null || _current is null)
        {
            PathText.Text = "No archive open";
            SetEnabled(UpButton, false);
            UpdateStatus();
            RowsChanged();
            return;
        }

        var query = FindBox.Text.Trim();
        bool searching = query.Length > 0;
        var nodes = searching
            ? _root.Descendants().Where(n => n.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            : _current.Children;

        if (!searching && !_current.IsRoot) _rows.Add(EntryRow.Up());
        foreach (var node in Sort(nodes)) _rows.Add(EntryRow.From(node, showFullPath: searching));

        var archiveName = Path.GetFileName(_listing.ArchivePath);
        PathText.Text = searching ? $"{archiveName}   ·   files matching \"{query}\""
                      : _current.IsRoot ? archiveName
                      : archiveName + "\\" + _current.FullPath.Replace('/', '\\');
        SetEnabled(UpButton, !searching && !_current.IsRoot);
        RowsChanged();

        if (select is not null)
        {
            var row = _rows.FirstOrDefault(r => r.Node == select);
            if (row is not null)
            {
                FileList.SelectedItem = row;
                FileList.ScrollIntoView(row);
            }
        }
        UpdateStatus();
    }

    private IEnumerable<ArchiveNode> Sort(IEnumerable<ArchiveNode> nodes)
    {
        var folderFirst = nodes.OrderByDescending(n => n.IsFolder);
        var text = StringComparer.CurrentCultureIgnoreCase;
        var sorted = _sortBy switch
        {
            "Size" => By(folderFirst, n => n.Size),
            "Packed" => By(folderFirst, n => n.PackedSize),
            "Type" => By(folderFirst, n => ShellInfo.TypeName(n.Name, n.IsFolder), text),
            "Modified" => By(folderFirst, n => n.Modified ?? DateTime.MinValue),
            "Crc" => By(folderFirst, n => (uint)n.Crc),
            _ => By(folderFirst, n => n.Name, text),
        };
        return sorted.ThenBy(n => n.Name, text);
    }

    private IOrderedEnumerable<ArchiveNode> By<T>(IOrderedEnumerable<ArchiveNode> source, Func<ArchiveNode, T> key, IComparer<T>? comparer = null) =>
        _sortDescending ? source.ThenByDescending(key, comparer) : source.ThenBy(key, comparer);

    private void UpdateHeaders()
    {
        string Label(string tag, string text) => _sortBy == tag ? text + (_sortDescending ? "  ▼" : "  ▲") : text;
        NameHeader.Content = Label("Name", "Name");
        SizeHeader.Content = Label("Size", "Size");
        PackedHeader.Content = Label("Packed", "Packed");
        TypeHeader.Content = Label("Type", "Type");
        ModifiedHeader.Content = Label("Modified", "Modified");
        CrcHeader.Content = Label("Crc", "CRC32");
    }

    private void UpdateStatus()
    {
        if (_listing is null || _current is null)
        {
            SelectionText.Text = "";
            TotalText.Text = "";
            return;
        }

        var selected = SelectedNodes();
        if (selected.Count > 0)
        {
            long bytes = selected.Sum(n => n.Size);
            int files = selected.Sum(n => n.FileCount);
            SelectionText.Text = $"Selected {bytes:N0} bytes in {files:N0} {Plural(files, "file")}";
        }
        else
        {
            var parts = _listing.Parts.Count > 1 ? $" in {_listing.Parts.Count:N0} parts" : "";
            SelectionText.Text = $"{ArchiveFormats.DisplayName(_listing.Format)} archive{(_listing.IsSolid ? ", solid" : "")}, {ArchiveService.FormatBytes(_listing.ArchiveSize)}{parts}";
        }

        // Everything listed, folders included with all they hold, so a folder of 7 files doesn't read "0 bytes in 0 files".
        var shown = _rows.Where(r => r.Node is not null).Select(r => r.Node!).ToList();
        int folders = shown.Count(n => n.IsFolder);
        int fileCount = shown.Sum(n => n.FileCount);
        long total = shown.Sum(n => n.Size);
        TotalText.Text = $"Total {folders:N0} {Plural(folders, "folder")} and {total:N0} bytes in {fileCount:N0} {Plural(fileCount, "file")}";
    }

    private static string UniqueFilePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;

        var directory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var index = 2; ; index++)
        {
            var candidate = Path.Combine(directory, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    private static string Plural(int n, string word) => n == 1 ? word : word + "s";

    private List<ArchiveNode> SelectedNodes() =>
        FileList.SelectedItems.OfType<EntryRow>().Where(r => r.Node is not null).Select(r => r.Node!).ToList();

    // ---------- Navigation ----------

    private void OpenRow(EntryRow row)
    {
        if (row.IsParent) { GoUp(); return; }
        if (row.Node is not { } node) return;

        if (node.IsFolder && node.UnsafeReason is null)
        {
            _current = node;
            if (FindBox.Text.Length > 0) FindBox.Text = "";   // leaving the search results; this refreshes too
            Refresh();
            return;
        }
        _ = ViewAsync(node);
    }

    private void GoUp()
    {
        if (_current?.Parent is not { } parent) return;
        var from = _current;
        _current = parent;
        Refresh(select: from);
    }

    private void Up_Click(object sender, RoutedEventArgs e) => GoUp();

    private void EntryList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var row = (e.OriginalSource as FrameworkElement)?.DataContext as EntryRow ?? FileList.SelectedItem as EntryRow;
        if (row is not null) OpenRow(row);
    }

    private void EntryList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && FileList.SelectedItems.Count == 1 && FileList.SelectedItem is EntryRow row)
        {
            OpenRow(row);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Back)
        {
            GoUp();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete && EditProblem() is null)
        {
            _ = DeleteSelectedAsync();
            e.Handled = true;
        }
    }

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateStatus();
        // The first click of a double-click is enough to get the picture helper ready.
        if (FileList.SelectedItem is EntryRow { Node: { IsFolder: false } node } && IsPreviewableImage(node.Name)) ImageGalleryWindow.Prepare();
    }

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string ?? "Name";
        if (_sortBy == tag) _sortDescending = !_sortDescending;
        else
        {
            _sortBy = tag;
            _sortDescending = false;
        }
        UpdateHeaders();
        Refresh();
    }

    // ---------- Find ----------

    private void Find_Click(object sender, RoutedEventArgs e)
    {
        if (_listing is null) return;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
    }

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void FindBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            FindBox.Text = "";
            FileList.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Down)
        {
            if (_rows.Count > 0 && FileList.SelectedIndex < 0) FileList.SelectedIndex = 0;
            FileList.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    // ---------- Commands ----------

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var file = await picker.PickSingleFileAsync();
        if (file is not null) await LoadAsync(file.Path);
    }

    // ---------- Creating archives ----------

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        if (files is { Count: > 0 }) await CreateArchiveAsync(files.Select(f => f.Path).ToList());
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var folder = await PickFolderAsync();
        if (folder is not null) await CreateArchiveAsync(new List<string> { folder });
    }

    private static readonly CreateFormat[] CreateFormats = { CreateFormat.Zip, CreateFormat.Zipx, CreateFormat.SevenZip, CreateFormat.Rar, CreateFormat.TarGz, CreateFormat.TarBz2, CreateFormat.Tar, CreateFormat.TarZst, CreateFormat.Zst };
    private static readonly PackLevel[] PackLevels = { PackLevel.Normal, PackLevel.Maximum, PackLevel.Fast, PackLevel.Store };

    /// <summary>Asks for a name, format and place, makes the archive, then opens it.</summary>
    public async Task CreateArchiveAsync(IReadOnlyList<string> sources, int preferredFormatIndex = 0)
    {
        if (_busy || sources.Count == 0) return;
        await WhenLoadedAsync();   // started from Explorer, this runs before the window has a XamlRoot for its dialog

        var first = Path.TrimEndingDirectorySeparator(sources[0]);
        var saveIn = Path.GetDirectoryName(first);
        if (string.IsNullOrEmpty(saveIn)) saveIn = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        var summary = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            Text = sources.Count == 1
                ? "Packing " + Path.GetFileName(first)
                : $"Packing {sources.Count:N0} items: " + string.Join(", ", sources.Take(3).Select(p => Path.GetFileName(Path.TrimEndingDirectorySeparator(p)))) + (sources.Count > 3 ? ", …" : ""),
        };
        preferredFormatIndex = Math.Clamp(preferredFormatIndex, 0, CreateFormats.Length - 1);
        var preferredFormat = CreateFormats[preferredFormatIndex];
        var nameBox = new TextBox { Header = "Archive name", Text = ArchiveWriter.SuggestName(sources, preferredFormat) };
        var formatBox = new ComboBox { Header = "Format", ItemsSource = CreateFormats.Select(ArchiveWriter.DisplayName).ToList(), SelectedIndex = 0, MinWidth = 170 };
        var levelBox = new ComboBox
        {
            Header = "Compression",
            ItemsSource = new List<string> { "Normal", "Maximum (slower)", "Fast", "None (store only)" },
            SelectedIndex = 0,
            MinWidth = 170,
        };
        var volumeSizeBox = new TextBox { Header = "Split into volumes (MB)", PlaceholderText = "Leave blank for one file", Width = 190, IsEnabled = false };
        var volumeHint = new TextBlock { Text = "Available for 7Z. Parts are saved as .001, .002, and so on.", TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        var rarSolidBox = new CheckBox { Content = "Solid RAR archive", IsChecked = true, IsEnabled = false };
        bool sfxAvailable = File.Exists(SelfExtractor.DefaultModulePath);
        var sfxBox = new CheckBox { Content = "Self-extracting (.exe)", IsEnabled = false };
        var sfxHint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.4,
            Text = sfxAvailable
                ? "Available for 7Z. Makes a program that unpacks itself, for people without an archive app. Some email services block .exe files, and Windows may warn before running one from someone else."
                : "This copy of Arca is missing 7-Zip's extractor (7-Zip\\7z.sfx), so it can't make self-extracting archives.",
        };
        var rarRecoveryBox = new TextBox { Header = "RAR recovery record (%)", Text = "5", Width = 190, IsEnabled = false };
        var passwordBox = new PasswordBox { Header = "Password (optional)", MinWidth = 200 };
        var repeatBox = new PasswordBox { Header = "Type it again", MinWidth = 200 };
        var passwordHint = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        var whereText = new TextBlock { Text = saveIn, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var changeButton = new Button { Content = "Change…" };
        var problem = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };

        var singleFile = sources.Count == 1 && File.Exists(first) ? first : null;
        string TargetExtension(CreateFormat format) => sfxBox.IsChecked == true ? ".exe" : ArchiveWriter.Extension(format);

        void UpdateFormatOptions()
        {
            var format = CreateFormats[Math.Max(0, formatBox.SelectedIndex)];
            sfxBox.IsEnabled = sfxAvailable && format == CreateFormat.SevenZip;
            if (!sfxBox.IsEnabled) sfxBox.IsChecked = false;
            sfxHint.Opacity = sfxBox.IsEnabled ? 0.75 : 0.4;
            var stem = StripArchiveExtension(nameBox.Text.Trim());
            // A .zst keeps the file's own extension in its name ("notes.txt.zst"), since that is all it has to go by.
            if (singleFile is not null)
            {
                if (format == CreateFormat.Zst && stem == Path.GetFileNameWithoutExtension(singleFile)) stem = Path.GetFileName(singleFile);
                else if (format != CreateFormat.Zst && stem == Path.GetFileName(singleFile)) stem = Path.GetFileNameWithoutExtension(singleFile);
            }
            nameBox.Text = stem + TargetExtension(format);
            levelBox.IsEnabled = format != CreateFormat.Tar;   // plain TAR isn't compressed
            volumeSizeBox.IsEnabled = format == CreateFormat.SevenZip && sfxBox.IsChecked != true;   // an .exe is one file
            if (!volumeSizeBox.IsEnabled) volumeSizeBox.Text = "";
            volumeHint.Opacity = volumeSizeBox.IsEnabled ? 0.75 : 0.4;

            UpdatePasswordHint();
        }
        formatBox.SelectionChanged += (_, _) => UpdateFormatOptions();
        sfxBox.Checked += (_, _) => UpdateFormatOptions();
        sfxBox.Unchecked += (_, _) => UpdateFormatOptions();
        passwordBox.PasswordChanged += (_, _) => UpdatePasswordHint();

        void UpdatePasswordHint()
        {
            var format = CreateFormats[Math.Max(0, formatBox.SelectedIndex)];
            bool can = ArchiveWriter.SupportsPassword(format);
            passwordBox.IsEnabled = repeatBox.IsEnabled = can;
            passwordHint.Text = !can
                ? format == CreateFormat.Rar ? "RAR password creation is not enabled yet. This release creates unencrypted RAR5 archives."
                    : format is CreateFormat.TarZst or CreateFormat.Zst ? "Zstandard archives cannot have a password. Choose ZIP or 7Z for one."
                    : "TAR archives cannot have a password. Choose ZIP or 7Z for one."
                : passwordBox.Password.Length == 0
                    ? "Leave empty for no password."
                    : format == CreateFormat.SevenZip
                        ? "Encrypted with AES-256. File names are hidden too, so nothing in it can be seen without the password."
                        : "Encrypted with AES-256. File names stay visible, and Windows' own zip folders can't open it: use Arca or 7-Zip.";
        }
        UpdatePasswordHint();
        if (preferredFormatIndex != 0) formatBox.SelectedIndex = preferredFormatIndex;

        // Presets fill in the format and compression; changing either by hand makes it Custom again.
        var presets = Enum.GetValues<CreatePreset>();
        var presetBox = new ComboBox { Header = "Preset", ItemsSource = presets.Select(CreatePresets.DisplayName).ToList(), SelectedIndex = 0, MinWidth = 170 };
        var presetHint = new TextBlock { Text = CreatePresets.Hint(CreatePreset.Custom), TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        bool applyingPreset = false;
        presetBox.SelectionChanged += (_, _) =>
        {
            var preset = presets[Math.Max(0, presetBox.SelectedIndex)];
            presetHint.Text = CreatePresets.Hint(preset);
            if (CreatePresets.Settings(preset) is not { } settings) return;
            applyingPreset = true;
            try
            {
                sfxBox.IsChecked = false;      // a preset makes one ordinary archive
                volumeSizeBox.Text = "";
                formatBox.SelectedIndex = Array.IndexOf(CreateFormats, settings.Format);
                levelBox.SelectedIndex = Array.IndexOf(PackLevels, settings.Level);
                if (preset == CreatePreset.Backup)
                    nameBox.Text = CreatePresets.WithDate(StripArchiveExtension(nameBox.Text.Trim()), DateTime.Now) + TargetExtension(settings.Format);
            }
            finally
            {
                applyingPreset = false;
            }
        };
        void BackToCustom() { if (!applyingPreset) presetBox.SelectedIndex = 0; }
        formatBox.SelectionChanged += (_, _) => BackToCustom();
        levelBox.SelectionChanged += (_, _) => BackToCustom();
        sfxBox.Checked += (_, _) => BackToCustom();
        changeButton.Click += async (_, _) =>
        {
            var picked = await PickFolderAsync();
            if (picked is null) return;
            saveIn = picked;
            whereText.Text = picked;
        };

        var whereRow = new Grid { ColumnSpacing = 8 };
        whereRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        whereRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(changeButton, 1);
        whereRow.Children.Add(whereText);
        whereRow.Children.Add(changeButton);

        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        options.Children.Add(formatBox);
        options.Children.Add(levelBox);

        var passwords = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        passwords.Children.Add(passwordBox);
        passwords.Children.Add(repeatBox);

        var panel = new StackPanel { Spacing = 14, MinWidth = 420 };
        panel.Children.Add(summary);
        panel.Children.Add(presetBox);
        panel.Children.Add(presetHint);
        panel.Children.Add(nameBox);
        panel.Children.Add(options);
        panel.Children.Add(sfxBox);
        panel.Children.Add(sfxHint);
        panel.Children.Add(volumeSizeBox);
        panel.Children.Add(volumeHint);
        panel.Children.Add(rarSolidBox);
        panel.Children.Add(rarRecoveryBox);
        panel.Children.Add(passwords);
        panel.Children.Add(passwordHint);
        panel.Children.Add(new TextBlock { Text = "Save in", Margin = new Thickness(0, 0, 0, -8) });
        panel.Children.Add(whereRow);
        panel.Children.Add(problem);

        string target = "";
        var dialog = new ContentDialog
        {
            Title = "New archive",
            Content = panel,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var format = CreateFormats[Math.Max(0, formatBox.SelectedIndex)];
            var name = nameBox.Text.Trim();
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                problem.Message = "Give the archive a name without \\ / : * ? \" < > or |.";
                problem.IsOpen = true;
                args.Cancel = true;
                return;
            }
            if (format == CreateFormat.Zst && singleFile is null)
            {
                problem.Message = "A .zst holds one file. For several files or a folder, choose TAR.ZST.";
                problem.IsOpen = true;
                args.Cancel = true;
                return;
            }
            if (format == CreateFormat.Rar && (!int.TryParse(rarRecoveryBox.Text, out var recoveryPercent) || recoveryPercent is < 0 or > 100))
            {
                problem.Message = "RAR recovery record must be a whole number from 0 to 100 percent.";
                problem.IsOpen = true;
                args.Cancel = true;
                return;
            }
            if (passwordBox.IsEnabled && passwordBox.Password != repeatBox.Password)
            {
                problem.Message = "The two passwords don't match. Type the same password in both boxes.";
                problem.IsOpen = true;
                args.Cancel = true;
                return;
            }
            if (!name.EndsWith(TargetExtension(format), StringComparison.OrdinalIgnoreCase))
                name = StripArchiveExtension(name) + TargetExtension(format);
            var candidate = Path.Combine(saveIn, name);
            var volumeText = volumeSizeBox.Text.Trim();
            if (volumeText.Length > 0 &&
                (!long.TryParse(volumeText, out var volumeMb) || volumeMb < 1 || volumeMb > 1_048_576))
            {
                problem.Message = "Enter a whole volume size between 1 and 1,048,576 MB, or leave it blank.";
                problem.IsOpen = true;
                args.Cancel = true;
                return;
            }
            if (File.Exists(candidate) || Directory.Exists(candidate) ||
                (volumeText.Length > 0 && (File.Exists(candidate + ".001") || Directory.Exists(candidate + ".001"))))
            {
                problem.Message = $"{name} already exists there. Choose another name or place.";
                problem.IsOpen = true;
                args.Cancel = true;
                return;
            }
            target = candidate;
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || target.Length == 0) return;

        var createOptions = new CreateOptions
        {
            Format = CreateFormats[Math.Max(0, formatBox.SelectedIndex)],
            Level = PackLevels[Math.Max(0, levelBox.SelectedIndex)],
            Password = passwordBox.IsEnabled && passwordBox.Password.Length > 0 ? passwordBox.Password : null,
            VolumeSizeBytes = long.TryParse(volumeSizeBox.Text.Trim(), out var volumeMb) && volumeMb > 0
                ? checked(volumeMb * 1024L * 1024L) : 0,
            RarSolid = rarSolidBox.IsChecked == true,
            RarRecoveryRecordPercent = int.TryParse(rarRecoveryBox.Text, out var recoveryPercent) ? recoveryPercent : 5,
            SelfExtracting = sfxBox.IsChecked == true,
        };
        var chosenPreset = presets[Math.Max(0, presetBox.SelectedIndex)];
        var archiveName = Path.GetFileName(target);

        HideMessage();
        SetBusy("Creating " + archiveName + "…");
        var token = NewToken();
        // 7-Zip reports how far it is through the bytes, not a file count.
        var progress = new Progress<ExtractProgress>(p => ReportProgress(p, 0, "Packing"));
        CreateResult result;
        try
        {
            result = await Task.Run(() => ArchiveWriter.Create(target, sources, createOptions, progress, token), token);
        }
        catch (OperationCanceledException)
        {
            ShowMessage(InfoBarSeverity.Informational, "Cancelled", "No archive was made.");
            OperationNotifications.Show("Archive creation cancelled", archiveName);
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't create " + archiveName, ex.Message);
            OperationNotifications.Show("Archive creation failed", archiveName + ": " + ex.Message);
            return;
        }
        finally
        {
            SetBusy(null);
        }

        if (createOptions.SelfExtracting)
        {
            // An .exe is a program, not something Arca opens, so show where it is instead of opening it.
            long exeSize = 0;
            try { exeSize = new FileInfo(result.ArchivePath).Length; } catch (IOException) { }
            var packed = $"{result.FilesAdded:N0} {Plural(result.FilesAdded, "file")} ({ArchiveService.FormatBytes(result.BytesAdded)}) packed into {ArchiveService.FormatBytes(exeSize)}. Running it asks where to unpack them.";
            if (result.Skipped.Count > 0)
                packed += $"\n{result.Skipped.Count:N0} {Plural(result.Skipped.Count, "item")} left out, e.g. {result.Skipped[0].Path}: {result.Skipped[0].Reason}";
            ShowMessage(result.Skipped.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success, "Created " + archiveName, packed,
                OpenFolderButton(Path.GetDirectoryName(result.ArchivePath)!));
            OperationNotifications.Show("Self-extracting archive created", archiveName);
            return;
        }

        await LoadAsync(result.ArchivePath, createOptions.Password);

        long size = 0;
        int volumeCount = 1;
        try
        {
            if (_listing is { Parts.Count: > 1 } listing)
            {
                volumeCount = listing.Parts.Count;
                size = listing.Parts.Sum(p => new FileInfo(p).Length);
            }
            else size = new FileInfo(result.ArchivePath).Length;
        }
        catch (IOException) { }
        var volumeSummary = volumeCount > 1 ? $" across {volumeCount:N0} volumes" : "";
        var message = $"{result.FilesAdded:N0} {Plural(result.FilesAdded, "file")} ({ArchiveService.FormatBytes(result.BytesAdded)}) packed into {ArchiveService.FormatBytes(size)}{volumeSummary}.";

        // What the preset promised: a size check for email, a read-back check for a backup.
        string? presetProblem = null;
        if (CreatePresets.TooBigForEmail(chosenPreset, size))
            presetProblem = $"At {ArchiveService.FormatBytes(size)} it is probably too big to email: most services stop at about 20 MB. " +
                "Share it with a OneDrive link instead, or make a 7Z split into parts.";
        if (CreatePresets.TestsAfterCreating(chosenPreset))
        {
            SetBusy("Checking the backup…");
            try
            {
                var check = await Task.Run(() => ArchiveService.Test(result.ArchivePath, createOptions.Password, null, token), token);
                if (check.AllGood && check.Skipped.Count == 0)
                    message += $"\nChecked: all {check.FilesOk:N0} {Plural(check.FilesOk, "file")} read back without errors.";
                else
                    presetProblem = "The check after making the backup found problems: " +
                        (check.AbortReason ?? string.Join("; ", check.Failed.Concat(check.Skipped).Take(3).Select(f => $"{f.Path}: {f.Reason}"))) +
                        ". Don't rely on this backup; make it again, ideally on another drive.";
            }
            catch (OperationCanceledException)
            {
                message += "\nThe check of the backup was cancelled: use Test to check it later.";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                presetProblem = "The backup was made, but checking it failed: " + ex.Message;
            }
            finally
            {
                SetBusy(null);
            }
        }
        if (presetProblem is not null && result.Skipped.Count == 0)
        {
            ShowMessage(InfoBarSeverity.Warning, "Created " + archiveName + ", but check this", message + "\n" + presetProblem);
            OperationNotifications.Show("Archive created with a warning", presetProblem);
            return;
        }
        if (presetProblem is not null) message += "\n" + presetProblem;

        if (result.Skipped.Count > 0)
        {
            var examples = string.Join("\n", result.Skipped.Take(5).Select(s => $"• {s.Path}: {s.Reason}"));
            var more = result.Skipped.Count > 5 ? $"\n…and {result.Skipped.Count - 5:N0} more." : "";
            ShowMessage(InfoBarSeverity.Warning, $"Created {archiveName}, but {result.Skipped.Count:N0} {Plural(result.Skipped.Count, "item")} left out",
                message + "\n" + examples + more);
            OperationNotifications.Show("Archive created with warnings", $"{result.Skipped.Count:N0} items were left out of {archiveName}.");
        }
        else
        {
            ShowMessage(InfoBarSeverity.Success, "Created " + archiveName, message);
            OperationNotifications.Show("Archive created", message);
        }
    }

    private static string StripArchiveExtension(string name)
    {
        foreach (var ext in new[] { ".tar.gz", ".tar.bz2", ".tar.zst", ".tgz", ".tar", ".zst", ".zipx", ".zip", ".7z", ".exe" })
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return name[..^ext.Length];
        return name;
    }

    private static bool IsReadableArchive(string path)
    {
        return ArchiveService.CanOpen(path);
    }

    private async void CloseArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !await SettleEditsAsync()) return;
        HideMessage();
        ShowArchive(null);
    }

    private async void Exit_Click(object sender, RoutedEventArgs e)
    {
        // Close() from code doesn't raise AppWindow.Closing, so the question about unsaved edits is asked here.
        if (!await SettleEditsAsync()) return;
        _closeConfirmed = true;
        Close();
    }

    private async void Extract_Click(object sender, RoutedEventArgs e)
    {
        if (_listing is null || _root is null || _current is null || _busy) return;
        var listing = _listing;
        var selection = SelectedNodes();
        bool searching = FindBox.Text.Trim().Length > 0;

        var folder = await PickFolderAsync();
        if (folder is null) return;

        var scope = selection.Count > 0
            ? selection.SelectMany(n => n.IsFolder ? n.Descendants().Prepend(n) : new[] { n })
            : _root.Descendants();
        if (scope.Any(n => n.IsEncrypted) && !await EnsurePasswordAsync()) return;
        long expectedBytes = scope.Where(n => !n.IsFolder).Sum(n => Math.Max(0, n.Size));

        var options = new ExtractOptions
        {
            Password = _password,
            SmartFolder = _settings.SmartFolder,
            PropagateMarkOfTheWeb = _settings.KeepInternetMark,
            Only = selection.Count > 0 ? selection.Select(n => n.FullPath).ToList() : null,
            // A selection made inside a folder lands without that folder's path, as in File Explorer.
            StripPrefix = selection.Count > 0 && !searching ? _current.FullPath : null,
        };

        HideMessage();
        SetBusy("Extracting…");
        var token = NewToken();
        var progress = new Progress<ExtractProgress>(p => ReportProgress(p, expectedBytes, "Extracting"));
        try
        {
            var result = await Task.Run(() => ArchiveService.Extract(listing.ArchivePath, folder, options, progress, token), token);
            if (result.Skipped.Count > 0) _password = null; // a wrong password shows up as skipped files: ask again next time
            ShowExtractResult(result);
        }
        catch (OperationCanceledException)
        {
            ShowMessage(InfoBarSeverity.Informational, "Extraction cancelled", "Files already written were left where they are.");
            OperationNotifications.Show("Extraction cancelled", "Files already written were left in the destination folder.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Extraction failed", ex.Message);
            OperationNotifications.Show("Extraction failed", ex.Message);
        }
        finally
        {
            SetBusy(null);
        }
    }

    private void ShowExtractResult(ExtractResult result)
    {
        if (!result.Completed)
        {
            ShowMessage(InfoBarSeverity.Error, "Extraction stopped before the end",
                result.AbortReason + $"\nFiles already written ({result.FilesExtracted:N0}) are in {result.Destination}.", OpenFolderButton(result.Destination));
            OperationNotifications.Show("Extraction stopped before the end", result.AbortReason);
            return;
        }

        var message = $"{result.FilesExtracted:N0} {Plural(result.FilesExtracted, "file")} ({ArchiveService.FormatBytes(result.BytesWritten)}) extracted to {result.Destination}";
        if (result.Skipped.Count > 0)
        {
            var examples = string.Join("\n", result.Skipped.Take(5).Select(s => $"• {s.Path}: {s.Reason}"));
            var more = result.Skipped.Count > 5 ? $"\n…and {result.Skipped.Count - 5:N0} more." : "";
            ShowMessage(InfoBarSeverity.Warning, $"{result.Skipped.Count:N0} {(result.Skipped.Count == 1 ? "entry" : "entries")} skipped",
                message + "\n" + examples + more, OpenFolderButton(result.Destination));
            OperationNotifications.Show("Extraction completed with skipped entries", message);
        }
        else
        {
            ShowMessage(InfoBarSeverity.Success, "Done", message, OpenFolderButton(result.Destination));
            OperationNotifications.Show("Extraction complete", message);
        }
    }

    private static Button OpenFolderButton(string folder)
    {
        var button = new Button { Content = "Open folder" };
        button.Click += (_, _) =>
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            psi.ArgumentList.Add(folder);
            Process.Start(psi);
        };
        return button;
    }

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        if (_listing is null || _root is null || _busy) return;
        var listing = _listing;
        if (_root.Descendants().Any(n => n.IsEncrypted) && !await EnsurePasswordAsync()) return;

        var directory = Path.GetDirectoryName(listing.ArchivePath) ?? Environment.CurrentDirectory;
        var stem = Path.GetFileNameWithoutExtension(listing.ArchivePath);
        var output = UniqueFilePath(Path.Combine(directory, stem + ".repaired.zip"));
        var confirm = new ContentDialog
        {
            Title = "Recover readable files?",
            Content = $"Arca will test {Path.GetFileName(listing.ArchivePath)}, copy only safe files whose data and checksums can be read, and create {Path.GetFileName(output)}. The original archive and all its parts will be left untouched. The recovered archive will be a new ZIP.",
            PrimaryButtonText = "Recover",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        HideMessage();
        SetBusy("Checking archive and recovering readable files…");
        var token = NewToken();
        var progress = new Progress<ExtractProgress>(p => ReportProgress(p, listing.TotalSize, "Recovering"));
        try
        {
            var result = await Task.Run(
                () => ArchiveRepairService.RepairToZip(listing.ArchivePath, output, _password, progress, token),
                token);
            var summary = $"{result.FilesRecovered:N0} {Plural(result.FilesRecovered, "file")} recovered ({ArchiveService.FormatBytes(result.BytesRecovered)}) to {result.ArchivePath}. The original was not changed.";
            OperationNotifications.Show("Archive recovery complete", summary);
            if (result.Skipped.Count > 0)
            {
                var details = string.Join("\n", result.Skipped.Take(8).Select(s => $"• {s.Path}: {s.Reason}"));
                var more = result.Skipped.Count > 8 ? $"\n…and {result.Skipped.Count - 8:N0} more." : "";
                ShowMessage(InfoBarSeverity.Warning, $"Recovered {result.FilesRecovered:N0} files; {result.Skipped.Count:N0} entries omitted",
                    summary + "\n" + details + more, OpenFolderButton(directory));
            }
            else
            {
                ShowMessage(InfoBarSeverity.Success, "Recovery complete", summary, OpenFolderButton(directory));
            }
        }
        catch (OperationCanceledException)
        {
            ShowMessage(InfoBarSeverity.Informational, "Recovery cancelled", "The original archive was not changed. No replacement archive was published.");
            OperationNotifications.Show("Archive recovery cancelled", "The original archive was not changed.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Recovery couldn't finish", ex.Message);
            OperationNotifications.Show("Archive recovery failed", ex.Message);
        }
        finally
        {
            SetBusy(null);
        }
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (_listing is null || _root is null || _busy) return;
        var listing = _listing;
        if (_root.Descendants().Any(n => n.IsEncrypted)) await EnsurePasswordAsync(); // without one, locked files are skipped

        HideMessage();
        SetBusy("Testing…");
        var token = NewToken();
        var progress = new Progress<ExtractProgress>(p => ReportProgress(p, listing.TotalSize, "Testing"));
        try
        {
            var r = await Task.Run(() => ArchiveService.Test(listing.ArchivePath, _password, progress, token), token);
            var skipped = r.Skipped.Count > 0 ? $"\n{r.Skipped.Count:N0} {Plural(r.Skipped.Count, "file")} not checked, e.g. {r.Skipped[0].Path}: {r.Skipped[0].Reason}" : "";
            OperationNotifications.Show(r.Failed.Count == 0 && r.AbortReason is null ? "Archive test complete" : "Archive test found problems",
                $"{r.FilesOk:N0} files checked, {r.Failed.Count:N0} didn't pass, {r.Skipped.Count:N0} skipped.");
            if (r.AbortReason is not null)
                ShowMessage(InfoBarSeverity.Error, "Test stopped for safety", r.AbortReason);
            else if (r.Failed.Count == 0)
                ShowMessage(InfoBarSeverity.Success, "No errors found", $"{r.FilesOk:N0} {Plural(r.FilesOk, "file")} checked, {ArchiveService.FormatBytes(r.BytesRead)} read." + skipped);
            else
            {
                _password = null; // a wrong password also shows up as damaged files: ask again next time
                var list = string.Join("\n", r.Failed.Take(8).Select(f => $"• {f.Path}: {f.Reason}"));
                var more = r.Failed.Count > 8 ? $"\n…and {r.Failed.Count - 8:N0} more." : "";
                ShowMessage(InfoBarSeverity.Error, $"{r.Failed.Count:N0} {Plural(r.Failed.Count, "file")} didn't pass the test ({r.FilesOk:N0} fine)", list + more + skipped);
            }
        }
        catch (OperationCanceledException)
        {
            ShowMessage(InfoBarSeverity.Informational, "Test cancelled", "");
            OperationNotifications.Show("Archive test cancelled", Path.GetFileName(listing.ArchivePath));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "The test couldn't finish", ex.Message);
            OperationNotifications.Show("Archive test failed", ex.Message);
        }
        finally
        {
            SetBusy(null);
        }
    }

    private void View_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedNodes();
        var file = selected.FirstOrDefault(n => !n.IsFolder);
        if (file is not null) { _ = ViewAsync(file); return; }
        if (selected.FirstOrDefault() is { IsFolder: true } folder && folder.UnsafeReason is null)
        {
            _current = folder;
            Refresh();
            return;
        }
        ShowMessage(InfoBarSeverity.Informational, "Select a file to view", "Pick a file in the list, then press View (or double-click it).");
    }

    private const int MaxPreviewImages = 100;

    private static bool IsPreviewableImage(string name) => ThumbnailPlan.IsPicture(name) || ThumbnailPlan.NeedsWindowsExtension(name);

    /// <summary>
    /// Opens a bounded set of images from the current archive folder in the gallery. They are unpacked into Arca's private
    /// preview cache, or only into memory when a password protects them.
    /// </summary>
    private async Task PreviewImagesAsync(ArchiveNode selected)
    {
        if (_listing is null || _busy) return;
        var siblings = selected.Parent?.Children ?? new List<ArchiveNode> { selected };
        var (images, _) = ImagePreviewPlan.Select(
            siblings.Where(n => !n.IsFolder && n.UnsafeReason is null && IsPreviewableImage(n.Name)), selected, MaxPreviewImages);

        var listing = _listing;
        var temp = Path.Combine(ViewRoot, Guid.NewGuid().ToString("N")[..12]);
        var options = new ExtractOptions
        {
            Only = images.Select(n => n.FullPath).ToArray(),
            SmartFolder = false,
            Password = _password,
            PropagateMarkOfTheWeb = true,   // the files sit in the temp folder until the gallery closes; keep them marked as downloaded
            Overwrite = OverwriteMode.Overwrite,
            Limits = new SafetyLimits { MaxTotalBytes = 256L * 1024 * 1024, MaxEntries = 1_000_000, MaxRatio = 200 },
        };

        HideMessage();
        SetBusy("Preparing image previews…");
        var token = NewToken();
        var handedToGallery = false;
        var inMemory = _password is not null || images.Any(n => n.IsEncrypted);
        ImageGalleryWindow.Prepare();
        try
        {
            string? abortReason;
            List<SkippedEntry> skipped;
            List<(ArchiveNode Node, GalleryPicture Picture)> ready;
            if (inMemory)
            {
                var result = await Task.Run(() => ArchiveService.ReadIntoMemory(listing.ArchivePath, options.Only, options.Password, options.Limits, token), token);
                (abortReason, skipped) = (result.AbortReason, result.Skipped);
                ready = images.Where(n => result.Files.ContainsKey(n.FullPath))
                    .Select(n => (n, new GalleryPicture(n.Name, () => result.Files[n.FullPath]))).ToList();
            }
            else
            {
                var result = await Task.Run(() => ArchiveService.Extract(listing.ArchivePath, temp, options, null, token), token);
                (abortReason, skipped) = (result.AbortReason, result.Skipped);
                ready = images
                    .Select(n => (Node: n, File: Path.Combine(result.Destination, n.FullPath.Replace('/', Path.DirectorySeparatorChar))))
                    .Where(x => File.Exists(x.File))
                    .Select(x => (x.Node, new GalleryPicture(x.Node.Name, () => File.ReadAllBytes(x.File)))).ToList();
            }
            if (ready.Count == 0)
            {
                if (inMemory) _password = null;   // it may have been wrong: ask again next time
                ShowMessage(InfoBarSeverity.Warning, "No images could be previewed", abortReason ?? skipped.FirstOrDefault()?.Reason ?? "The selected images could not be read.");
                return;
            }
            var start = Math.Max(0, ready.FindIndex(x => ReferenceEquals(x.Node, selected)));
            new ImageGalleryWindow(ready.Select(x => x.Picture).ToList(), start, inMemory ? null : temp, Root).Activate();
            handedToGallery = true;   // the gallery deletes the folder when it closes
            if (abortReason is not null || ready.Count < images.Count)
                ShowMessage(InfoBarSeverity.Warning, "Preview is limited", $"{ready.Count:N0} of {images.Count:N0} images were prepared. "
                    + (skipped.Count > 0 ? $"{skipped[0].Path}: {skipped[0].Reason}" : "Arca limits a preview session to 256 MB and 100 images."));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't prepare image previews", ex.Message);
        }
        finally
        {
            SetBusy(null);
            if (!handedToGallery)
            {
                DeleteFolderInBackground(temp);
                ImageGalleryWindow.EndHelperIfUnused();
            }
        }
    }

    private static void DeleteFolderInBackground(string folder)
    {
        _ = Task.Run(() =>
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the startup cleanup removes it later */ }
        });
    }

    /// <summary>Extracts one file to a private temporary folder and opens it in its usual app. Programs and scripts are refused.</summary>
    private async Task ViewAsync(ArchiveNode node)
    {
        if (_listing is null || _busy) return;
        if (node.UnsafeReason is not null)
        {
            ShowMessage(InfoBarSeverity.Warning, "Arca won't open this file", "Its name is unsafe: " + node.UnsafeReason + ".");
            return;
        }
        if (Runnable.Contains(Path.GetExtension(node.Name)))
        {
            ShowMessage(InfoBarSeverity.Warning, "Arca doesn't run programs from inside an archive",
                $"{node.Name} is a program, script or shortcut. Extract it first, and only run it if you trust where it came from.");
            return;
        }
        if (node.IsEncrypted && !await EnsurePasswordAsync()) return;
        // HEIC and AVIF need an extension from the Store. Without it, the file opens in whatever app is set for it, as before.
        if (ThumbnailPlan.IsPicture(node.Name) || ThumbnailPlan.NeedsWindowsExtension(node.Name) && await CanOpenAsync(node.Name))
        {
            await PreviewImagesAsync(node);
            return;
        }

        var listing = _listing;
        var temp = Path.Combine(ViewRoot, Guid.NewGuid().ToString("N")[..12]);
        var options = new ExtractOptions
        {
            Only = new[] { node.FullPath },
            StripPrefix = node.Parent?.FullPath,
            SmartFolder = false,
            Password = _password,
            PropagateMarkOfTheWeb = true,   // always, so the opening app treats it as downloaded
            Overwrite = OverwriteMode.Overwrite,
        };

        HideMessage();
        SetBusy("Opening " + node.Name + "…");
        var token = NewToken();
        try
        {
            var r = await Task.Run(() => ArchiveService.Extract(listing.ArchivePath, temp, options, null, token), token);
            var path = Path.Combine(r.Destination, node.Name);
            if (r.FilesExtracted == 1 && File.Exists(path))
            {
                // Fingerprinted before its app can touch it, and off the UI thread: the file may be large.
                var edited = await Task.Run(() => StartEditing(listing, node, path));
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                if (edited is not null) WatchForEdits(edited);
            }
            else
            {
                _password = null;
                ShowMessage(InfoBarSeverity.Error, "Couldn't open " + node.Name, r.AbortReason ?? r.Skipped.FirstOrDefault()?.Reason ?? "The file couldn't be read.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't open " + node.Name, ex.Message);
        }
        finally
        {
            SetBusy(null);
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static EditedFile? StartEditing(ArchiveListing listing, ArchiveNode node, string path)
    {
        try { return EditedFile.Start(listing.ArchivePath, node.FullPath, path); }
        catch (IOException) { return null; }
    }

    /// <summary>Watches a file just opened with View, so changes saved in its app can be offered back to the archive.</summary>
    private void WatchForEdits(EditedFile file)
    {
        // Apps save in different ways (write in place, or write a temporary file and rename it over this one), so
        // every kind of event just restarts the timer; the content is compared once things are quiet.
        var watcher = new FileSystemWatcher(Path.GetDirectoryName(file.LocalPath)!, file.Name)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };
        watcher.Changed += (_, _) => DispatcherQueue.TryEnqueue(RestartEditTimer);
        watcher.Created += (_, _) => DispatcherQueue.TryEnqueue(RestartEditTimer);
        watcher.Renamed += (_, _) => DispatcherQueue.TryEnqueue(RestartEditTimer);
        watcher.EnableRaisingEvents = true;
        _edits.Add(new EditWatch(file, watcher));
    }

    /// <summary>Stops watching files opened from any archive other than <paramref name="keepFor"/> (null: all of them).</summary>
    private void StopWatchingEdits(string? keepFor)
    {
        foreach (var edit in _edits.Where(x => keepFor is null || !SamePath(x.File.ArchivePath, keepFor)).ToList())
        {
            edit.Watcher.Dispose();
            _edits.Remove(edit);
        }
    }

    private void RestartEditTimer()
    {
        if (_editTimer is null)
        {
            _editTimer = DispatcherQueue.CreateTimer();
            _editTimer.Interval = TimeSpan.FromSeconds(1.5);   // lets an app finish writing before the file is read
            _editTimer.IsRepeating = false;
            _editTimer.Tick += (_, _) => OfferToSaveEdits();
        }
        _editTimer.Stop();
        _editTimer.Start();
    }

    private async void OfferToSaveEdits()
    {
        if (_busy)
        {
            RestartEditTimer();
            return;
        }
        var files = _edits.Select(x => x.File).ToList();
        if (await Task.Run(() => files.FirstOrDefault(f => f.HasChanged())) is not { } file || _busy) return;

        if (EditProblem() is not null)
        {
            var show = new Button { Content = "Show the edited file" };
            show.Click += (_, _) =>
            {
                file.Dismiss();
                HideMessage();
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file.LocalPath}\"") { UseShellExecute = true });
            };
            ShowMessage(InfoBarSeverity.Warning, file.Name + " was changed",
                Path.GetFileName(file.ArchivePath) + " can't be changed, so the edits can't go back into it. Save the file somewhere else to keep them: Arca removes its temporary copies after a day.", show);
            return;
        }

        var save = new Button { Content = "Save into archive" };
        save.Click += async (_, _) => await SaveEditAsync(file);
        ShowMessage(InfoBarSeverity.Informational, file.Name + " was changed",
            "Save the changes into " + Path.GetFileName(file.ArchivePath) + "?", save);
    }

    /// <summary>Puts the edited file back into the archive in place of the original. True when it's saved.</summary>
    private async Task<bool> SaveEditAsync(EditedFile file)
    {
        if (_busy || _listing is not { } listing || !SamePath(listing.ArchivePath, file.ArchivePath)) return false;
        if (!await PasswordForAddingAsync(listing)) return false;

        var stage = Path.Combine(ViewRoot, "save-" + Guid.NewGuid().ToString("N")[..12]);
        var snapshot = await Task.Run(() => file.Snapshot(stage));
        if (snapshot is null)
        {
            ShowMessage(InfoBarSeverity.Warning, "Couldn't read " + file.Name, "Its app may still be saving it. Try again in a moment.");
            return false;
        }
        try
        {
            var password = _password;
            var saved = await EditAsync("Saving " + file.Name + " into the archive…", (progress, token) =>
            {
                var result = ArchiveEditor.Add(listing, new[] { snapshot }, file.FolderInArchive, password, progress, token);
                if (result.FilesAdded != 1)
                    throw new IOException(result.Skipped.FirstOrDefault()?.Reason ?? file.Name + " couldn't be added.");
                return file.Name + " saved into " + Path.GetFileName(listing.ArchivePath);
            }, select: () => file.EntryPath);
            if (saved) file.MarkSaved(snapshot);
            return saved;
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Before the archive is closed or another one opened: asks about each edited file not yet saved into it. False
    /// when the person cancels, or a save they asked for didn't work, so whatever was about to happen shouldn't.
    /// </summary>
    private async Task<bool> SettleEditsAsync()
    {
        if (_edits.Any(x => x.File.HasChanged()) && _busy)
        {
            ShowMessage(InfoBarSeverity.Informational, "Arca is still working",
                "Some edited files aren't saved into the archive yet. Try again once the current job has finished.");
            return false;
        }
        foreach (var file in _edits.Select(x => x.File).Where(f => f.HasChanged()).ToList())
        {
            var canSave = EditProblem() is null;
            var dialog = new ContentDialog
            {
                Title = "Save changes to " + file.Name + "?",
                Content = new TextBlock
                {
                    Text = canSave
                        ? "It was changed after you opened it from " + Path.GetFileName(file.ArchivePath) + ", and the changes aren't in the archive yet."
                        : "It was changed after you opened it, but " + Path.GetFileName(file.ArchivePath) + " can't be changed. Save the file somewhere else first if you want to keep your changes.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = canSave ? "Save into archive" : "",
                SecondaryButtonText = canSave ? "Don't save" : "Discard changes",
                CloseButtonText = "Cancel",
                DefaultButton = canSave ? ContentDialogButton.Primary : ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.ActualTheme,
            };
            ContentDialogResult answer;
            try { answer = await dialog.ShowAsync(); }
            catch (COMException) { return false; }   // another dialog is already open
            switch (answer)
            {
                case ContentDialogResult.Primary:
                    if (!await SaveEditAsync(file)) return false;
                    break;
                case ContentDialogResult.Secondary:
                    file.Dismiss();
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static string ViewRoot => Path.Combine(AppBuild.TempFolder, "View");

    /// <summary>Files opened with View are kept a day (the app may still have them open), then removed.</summary>
    private static void CleanOldViewFiles()
    {
        try
        {
            if (!Directory.Exists(ViewRoot)) return;
            foreach (var dir in Directory.GetDirectories(ViewRoot))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) < DateTime.UtcNow.AddDays(-1)) Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_listing is null || _busy) return;
        var scanner = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(scanner))
        {
            ShowMessage(InfoBarSeverity.Warning, "Microsoft Defender isn't available",
                "Its command-line scanner wasn't found on this PC, so Arca can't ask it to scan. Another antivirus may still check files when you open them.");
            return;
        }

        var path = _listing.ArchivePath;
        var name = Path.GetFileName(path);
        HideMessage();
        SetBusy("Microsoft Defender is scanning " + name + "…");
        var token = NewToken();
        try
        {
            int code = await Task.Run(async () =>
            {
                var psi = new ProcessStartInfo(scanner)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var arg in new[] { "-Scan", "-ScanType", "3", "-File", path }) psi.ArgumentList.Add(arg);
                using var process = Process.Start(psi) ?? throw new InvalidOperationException("The scanner didn't start.");
                var output = process.StandardOutput.ReadToEndAsync(token);
                var errors = process.StandardError.ReadToEndAsync(token);
                try
                {
                    await process.WaitForExitAsync(token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    throw;
                }
                await Task.WhenAll(output, errors);
                return process.ExitCode;
            }, token);

            if (code == 0)
            {
                ShowMessage(InfoBarSeverity.Success, "Microsoft Defender found no threats",
                    $"It checked {name} and the files inside it. Defender only recognises known malware, so Arca's own safety checks still apply.");
                OperationNotifications.Show("Microsoft Defender scan complete", name + ": no threats found.");
            }
            else if (code == 2)
            {
                ShowMessage(InfoBarSeverity.Error, "Microsoft Defender found a threat",
                    $"Don't extract {name}. Defender will handle it as set in Windows Security (usually it moves the file to quarantine).");
                OperationNotifications.Show("Microsoft Defender found a threat", name + ". Do not extract it.");
            }
            else
            {
                ShowMessage(InfoBarSeverity.Warning, "The scan didn't finish", $"Defender's scanner stopped with code {code}.");
                OperationNotifications.Show("Microsoft Defender scan incomplete", name + ": exit code " + code + ".");
            }
        }
        catch (OperationCanceledException)
        {
            ShowMessage(InfoBarSeverity.Informational, "Scan cancelled", "");
            OperationNotifications.Show("Microsoft Defender scan cancelled", name);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "The scan couldn't run", ex.Message);
            OperationNotifications.Show("Microsoft Defender scan failed", ex.Message);
        }
        finally
        {
            SetBusy(null);
        }
    }

    private async void Info_Click(object sender, RoutedEventArgs e)
    {
        if (_listing is null || _root is null) return;
        var l = _listing;
        var all = _root.Descendants().ToList();
        int folders = all.Count(n => n.IsFolder);
        long unpacked = l.TotalSize, packed = l.TotalPacked;

        var grid = new Grid { ColumnSpacing = 20, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(string label, string value)
        {
            int r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var a = new TextBlock { Text = label, Opacity = 0.7 };
            var b = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(a, r);
            Grid.SetRow(b, r);
            Grid.SetColumn(b, 1);
            grid.Children.Add(a);
            grid.Children.Add(b);
        }

        Row("Archive", Path.GetFileName(l.ArchivePath));
        Row("Location", Path.GetDirectoryName(l.ArchivePath) ?? "");
        Row("Format", ArchiveFormats.DisplayName(l.Format) + (l.IsSolid ? ", solid" : ""));
        Row("Archive size", $"{ArchiveService.FormatBytes(l.ArchiveSize)} ({l.ArchiveSize:N0} bytes)");
        if (l.Parts.Count > 1)
            Row("Parts", $"{l.Parts.Count:N0}: {Path.GetFileName(l.Parts[0])} to {Path.GetFileName(l.Parts[^1])}");
        Row("Contents", $"{l.FileCount:N0} {Plural(l.FileCount, "file")} in {folders:N0} {Plural(folders, "folder")}");
        Row("Unpacked size", $"{ArchiveService.FormatBytes(unpacked)} ({unpacked:N0} bytes)");
        Row("Packed size", $"{ArchiveService.FormatBytes(packed)}" + (unpacked > 0 ? $" ({100.0 * packed / unpacked:0.#}% of the original)" : ""));
        Row("Password-protected", $"{all.Count(n => n.IsEncrypted):N0} {Plural(all.Count(n => n.IsEncrypted), "file")}");
        Row("From the internet", MarkOfTheWeb.Read(l.ArchivePath) is not null ? "Yes: extracted files keep the mark" : "No mark on this file");

        var panel = new StackPanel { Spacing = 16, MinWidth = 440 };
        panel.Children.Add(grid);
        var safety = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = l.Warnings.Count == 0
                ? "Safety checks: no unsafe names and no zip-bomb pattern."
                : "Safety checks:\n" + string.Join("\n", l.Warnings.Select(w => "• " + w.Message)),
        };
        panel.Children.Add(safety);

        var dialog = new ContentDialog
        {
            Title = "Archive info",
            Content = new ScrollViewer { Content = panel },
            CloseButtonText = "Close",
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        await dialog.ShowAsync();
    }

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_listing is null)
        {
            ShowMessage(InfoBarSeverity.Warning, "Open an archive first", "Open the first archive, then choose Compare with another archive.");
            return;
        }
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        if (Path.GetFullPath(file.Path).Equals(Path.GetFullPath(_listing.ArchivePath), StringComparison.OrdinalIgnoreCase))
        {
            ShowMessage(InfoBarSeverity.Informational, "Same archive selected", "Choose a different archive to compare.");
            return;
        }

        string? password = null;
        ArchiveListing other;
        SetBusy("Reading " + Path.GetFileName(file.Path) + "…");
        try
        {
            while (true)
            {
                try { other = await Task.Run(() => ArchiveService.List(file.Path, password)); break; }
                catch (PasswordRequiredException ex)
                {
                    password = await AskPasswordAsync(
                        ex.WrongPassword ? "That password is wrong" : "This archive is password-protected",
                        ex.WrongPassword ? "Try again. Passwords are case-sensitive." : "Enter the password to compare its contents.");
                    if (password is null) return;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't compare archives", ex.Message);
            return;
        }
        finally { SetBusy(null); }

        var firstPath = _listing.ArchivePath;
        var comparison = ArchiveComparer.Compare(_listing, other);
        var panel = new StackPanel { Spacing = 10, MinWidth = 560 };
        panel.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(firstPath) + "  ↔  " + Path.GetFileName(other.ArchivePath),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"Same: {comparison.SameCount:N0}    Changed: {comparison.ChangedCount:N0}    Only in first: {comparison.OnlyInFirstCount:N0}    Only in second: {comparison.OnlyInSecondCount:N0}",
            TextWrapping = TextWrapping.Wrap,
        });
        var lines = comparison.Items.Select(item => $"{item.Status,-14} {item.Path}\n    {item.Detail}").ToList();
        panel.Children.Add(new TextBlock
        {
            Text = lines.Count == 0 ? "The archives contain the same entries." :
                string.Join("\n", lines.Take(150)) + (lines.Count > 150 ? $"\n… and {lines.Count - 150:N0} more differences." : ""),
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });
        var dialog = new ContentDialog
        {
            Title = "Archive comparison",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            CloseButtonText = "Close",
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        await dialog.ShowAsync();
    }

    private async void About_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "Version " + AppBuild.Line, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        panel.Children.Add(new TextBlock
        {
            Text = "A free archive manager for Windows 11, part of the suite Integra installs and updates. No account, no telemetry.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock { Text = Integra.UpdatesNote, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new HyperlinkButton { Content = "Project page on GitHub", NavigateUri = new Uri("https://github.com/stephenstirling/arca"), Padding = new Thickness(0) });
        panel.Children.Add(new HyperlinkButton { Content = "Buy me a coffee", NavigateUri = new Uri("https://buymeacoffee.com/stephenstirling"), Padding = new Thickness(0) });

        var dialog = new ContentDialog
        {
            Title = "About Arca",
            Content = panel,
            CloseButtonText = "Close",
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        await dialog.ShowAsync();
    }

    /// <summary>Help › Updates: who keeps Arca up to date, with a button that opens Integra when it's installed.</summary>
    private async void Updates_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Updates",
            Content = new TextBlock { Text = Integra.UpdatesNote + (Integra.ExePath() is null ? "" : "\n\nThe button below opens Integra directly to its Updates page."), TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "Close",
            PrimaryButtonText = Integra.ExePath() is null ? "" : "Open Integra Updates",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) Integra.Open();
    }

    private async void DefaultApps_Click(object sender, RoutedEventArgs e)
    {
        // Register first, so the page lists Arca even if the background registration at start-up has not finished.
        await Task.Run(Associations.Register);
        await Windows.System.Launcher.LaunchUriAsync(Associations.DefaultAppsPage);
    }

    /// <summary>
    /// Options › Search inside archives: the folders whose archives Arca lists for Porta's search, and Update now. The
    /// update runs in the main window, with progress and Cancel, after the dialog closes.
    /// </summary>
    private async void SearchInsideArchives_Click(object sender, RoutedEventArgs e)
    {
        var folderList = new StackPanel { Spacing = 4 };

        void ShowFolders()
        {
            folderList.Children.Clear();
            if (_settings.IndexedFolders.Count == 0)
                folderList.Children.Add(new TextBlock { Text = "No folders yet.", Opacity = 0.75 });
            foreach (var folder in _settings.IndexedFolders.ToList())
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = folder, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                var remove = new Button { Content = "Remove" };
                remove.Click += (_, _) =>
                {
                    _settings.IndexedFolders.Remove(folder);
                    SettingsStore.Save(_settings);
                    ShowFolders();
                };
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                ToolTipService.SetToolTip(row, folder);
                folderList.Children.Add(row);
            }
        }

        var add = new Button { Content = "Add folder…" };
        add.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add("*");
            var picked = await picker.PickSingleFolderAsync();
            if (picked is null || _settings.IndexedFolders.Contains(picked.Path, StringComparer.OrdinalIgnoreCase)) return;
            _settings.IndexedFolders.Add(picked.Path);
            SettingsStore.Save(_settings);
            ShowFolders();
        };

        ShowFolders();
        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = "Arca can keep a list of the files inside the archives in these folders (and their subfolders), so Porta's "
                 + "search finds them. Nothing is extracted, and the list stays on this PC. Arca brings it up to date when it "
                 + "starts, at most every 6 hours.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(folderList);
        panel.Children.Add(add);
        if (_settings.LastIndexedUtc is { } last)
            panel.Children.Add(new TextBlock { Text = $"Last updated {last.ToLocalTime():g}.", Opacity = 0.75 });

        var dialog = new ContentDialog
        {
            Title = "Search inside archives",
            Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = "Update now",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await UpdateArchiveIndexAsync();
    }

    private async Task UpdateArchiveIndexAsync()
    {
        if (_busy) return;
        if (_settings.IndexedFolders.Count == 0)
        {
            ShowMessage(InfoBarSeverity.Informational, "No folders to index", "Add a folder in Options › Search inside archives first.");
            return;
        }
        HideMessage();
        SetBusy("Updating the archive list for Porta…");
        var token = NewToken();
        var folders = _settings.IndexedFolders.ToList();
        var progress = new Progress<ArchiveCatalogProgress>(p =>
            BusyText.Text = $"Indexing: {p.ArchivesDiscovered:N0} archives   {p.CurrentArchive}");
        try
        {
            var result = await Task.Run(() => ArchiveIndexer.TryUpdate(folders, progress, token), token);
            if (result is null)
            {
                ShowMessage(InfoBarSeverity.Informational, "Not updated",
                    folders.Any(Directory.Exists)
                        ? "Another Arca window is already updating the list. It finishes on its own."
                        : "None of the chosen folders can be reached right now (an unplugged drive?).");
                return;
            }
            _settings.LastIndexedUtc = DateTime.UtcNow;
            SettingsStore.Save(_settings);
            var summary = $"{result.ArchivesDiscovered:N0} {Plural(result.ArchivesDiscovered, "archive")}: {result.ArchivesIndexed:N0} read, "
                        + $"{result.ArchivesSkipped:N0} unchanged, {result.ArchivesRemoved:N0} removed.";
            if (result.Errors.Count > 0)
            {
                var examples = string.Join("\n", result.Errors.Take(3).Select(x => $"• {Path.GetFileName(x.ArchivePath)}: {x.Message}"));
                ShowMessage(InfoBarSeverity.Warning, $"{result.Errors.Count:N0} {Plural(result.Errors.Count, "archive")} couldn't be read",
                    summary + "\n" + examples);
            }
            else
            {
                ShowMessage(InfoBarSeverity.Success, "Archive list updated", summary);
            }
        }
        catch (OperationCanceledException)
        {
            ShowMessage(InfoBarSeverity.Informational, "Update cancelled", "Archives read so far are in the list.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't update the archive list", ex.Message);
        }
        finally
        {
            SetBusy(null);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is null || _cts.IsCancellationRequested) return;
        BusyText.Text = "Cancelling…";
        _taskbar.SetPaused();
        _cts.Cancel();
    }

    // ---------- Theme and options ----------

    private void ApplyTheme(string theme)
    {
        _settings.Theme = theme is "Light" or "Dark" ? theme : "System";
        Root.RequestedTheme = _settings.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        ThemeSystemItem.IsChecked = _settings.Theme == "System";
        ThemeLightItem.IsChecked = _settings.Theme == "Light";
        ThemeDarkItem.IsChecked = _settings.Theme == "Dark";
        UpdateThemeChrome();
    }

    /// <summary>Matches the theme button and the window's own caption buttons (minimise, maximise, close) to the theme in effect.</summary>
    private void UpdateThemeChrome()
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        ThemeIcon.Glyph = dark ? "" : "";   // the button shows what it switches to: sun or moon
        ThemeLabel.Text = dark ? "Light" : "Dark";
        var hint = dark ? "Switch to light mode" : "Switch to dark mode";
        ToolTipService.SetToolTip(ThemeButton, hint);
        AutomationProperties.SetName(ThemeButton, hint);

        var bar = AppWindow.TitleBar;
        var foreground = dark ? Colors.White : Colors.Black;
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = foreground;
        bar.ButtonInactiveForegroundColor = dark ? Windows.UI.Color.FromArgb(255, 140, 140, 140) : Windows.UI.Color.FromArgb(255, 120, 120, 120);
        bar.ButtonHoverForegroundColor = foreground;
        bar.ButtonHoverBackgroundColor = dark ? Windows.UI.Color.FromArgb(30, 255, 255, 255) : Windows.UI.Color.FromArgb(24, 0, 0, 0);
        bar.ButtonPressedForegroundColor = foreground;
        bar.ButtonPressedBackgroundColor = dark ? Windows.UI.Color.FromArgb(20, 255, 255, 255) : Windows.UI.Color.FromArgb(16, 0, 0, 0);
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(Root.ActualTheme == ElementTheme.Dark ? "Light" : "Dark");
        SettingsStore.Save(_settings);
    }

    private void ThemeItem_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme((sender as FrameworkElement)?.Tag as string ?? "System");
        SettingsStore.Save(_settings);
    }

    private void ExplorerMenu_Click(object sender, RoutedEventArgs e)
    {
        _settings.ExplorerMenu = ExplorerMenuItem.IsChecked;
        SettingsStore.Save(_settings);
        var on = _settings.ExplorerMenu;
        _ = Task.Run(() => Associations.ApplyExplorerMenu(on));
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        _settings.SmartFolder = SmartFolderItem.IsChecked;
        _settings.KeepInternetMark = KeepMarkItem.IsChecked;
        SettingsStore.Save(_settings);
    }

    // ---------- Helpers ----------

    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    /// <summary>Asks for the archive's password once; true when there is one to use.</summary>
    private async Task<bool> EnsurePasswordAsync()
    {
        if (_password is not null) return true;
        _password = await AskPasswordAsync("This archive has password-protected files", null);
        return _password is not null;
    }

    /// <summary>The password typed, or null when cancelled or left empty.</summary>
    private async Task<string?> AskPasswordAsync(string title, string? explanation)
    {
        var box = new PasswordBox { PlaceholderText = "Password" };
        var panel = new StackPanel { Spacing = 12 };
        if (explanation is not null) panel.Children.Add(new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || box.Password.Length == 0) return null;
        return box.Password;
    }

    private CancellationToken NewToken()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        return _cts.Token;
    }

    private void SetBusy(string? text)
    {
        _busy = text is not null;
        if (_busy) _ = _thumbs?.PauseAsync();   // whatever Arca was asked to do comes before thumbnails
        else _thumbs?.Resume(_password);
        BusyPanel.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        BusyText.Text = text ?? "";
        if (_busy)
        {
            BusyProgressBar.IsIndeterminate = true;
            BusyProgressBar.Value = 0;
            _taskbar.SetIndeterminate();
        }
        else
        {
            BusyProgressBar.IsIndeterminate = true;
            BusyProgressBar.Value = 0;
            _taskbar.Clear();
        }
        UpdateCommands();
    }

    private void ReportProgress(ExtractProgress progress, long total, string operation)
    {
        if (_cts?.IsCancellationRequested == true) return;
        BusyText.Text = progress.FilesExtracted > 0
            ? $"{operation}: {progress.FilesExtracted:N0} files, {ArchiveService.FormatBytes(progress.BytesWritten)}   {progress.CurrentEntry}"
            : $"{operation}: {ArchiveService.FormatBytes(progress.BytesWritten)}   {progress.CurrentEntry}";
        if (total > 0)
        {
            var completed = Math.Clamp(progress.BytesWritten, 0, total);
            BusyProgressBar.IsIndeterminate = false;
            BusyProgressBar.Value = completed * 100.0 / total;
            _taskbar.SetValue(completed, total);
        }
        else
        {
            BusyProgressBar.IsIndeterminate = true;
            _taskbar.SetIndeterminate();
        }
    }

    private void UpdateCommands()
    {
        SetEnabled(AddButton, !_busy);
        bool ready = _listing is not null && !_busy;
        foreach (var control in new Control[] { ExtractButton, TestButton, ViewButton, FindButton, InfoButton, ScanButton })
            SetEnabled(control, ready);
        RepairMenuItem.IsEnabled = ready;
        SetEnabled(FindBox, _listing is not null);

        bool editable = ready && EditProblem() is null;
        foreach (var item in new MenuFlyoutItem[] { AddIntoFilesItem, AddIntoFolderItem, AddIntoFilesMenuItem, AddIntoFolderMenuItem, NewFolderMenuItem, RenameMenuItem, DeleteMenuItem })
            item.IsEnabled = editable;
    }

    /// <summary>Disabled toolbar buttons also fade, since their icons keep the accent colour.</summary>
    private static void SetEnabled(Control control, bool enabled)
    {
        control.IsEnabled = enabled;
        control.Opacity = enabled ? 1 : 0.45;
    }

    private void ShowMessage(InfoBarSeverity severity, string title, string message, ButtonBase? action = null)
    {
        Bar.Severity = severity;
        Bar.Title = title;
        Bar.Message = message;
        Bar.ActionButton = action;
        Bar.IsOpen = true;
    }

    private void HideMessage()
    {
        Bar.IsOpen = false;
        Bar.ActionButton = null;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void ResizeForDpi(int width, int height)
    {
        uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
        double scale = dpi == 0 ? 1 : dpi / 96.0;
        AppWindow.Resize(new SizeInt32((int)(width * scale), (int)(height * scale)));
    }

    // ---------- Drag and drop ----------

    private Task WhenLoadedAsync()
    {
        if (Root.IsLoaded) return Task.CompletedTask;
        var loaded = new TaskCompletionSource();
        Root.Loaded += (_, _) => loaded.TrySetResult();
        return loaded.Task;
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        // Do not advertise a drop while an operation is running, or accept our own delayed drag-out data.
        if (_busy || _draggingOut || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = _listing is null
            ? "Open an archive, or create one from these files"
            : "Open, add to this archive, or create a new archive";
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_busy || _draggingOut || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (paths.Count == 0) return;

            // A single archive opens directly. Files and folders can be packed or added to the folder being viewed.
            if (paths.Count == 1 && File.Exists(paths[0]) && IsReadableArchive(paths[0]))
            {
                await LoadAsync(paths[0]);
                return;
            }
            if (_listing is not null && EditProblem() is null)
            {
                var dialog = new ContentDialog
                {
                    Title = paths.Count == 1 ? $"Add {Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0]))}?" : $"Add {paths.Count} items?",
                    Content = $"Add to {Path.GetFileName(_listing.ArchivePath)}{(_current is { IsRoot: false } current ? $", in the {current.Name} folder" : "")}, or make a new archive from them?",
                    PrimaryButtonText = "Add to this archive",
                    SecondaryButtonText = "New archive",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Root.XamlRoot,
                    RequestedTheme = Root.ActualTheme,
                };
                var choice = await dialog.ShowAsync();
                if (choice == ContentDialogResult.Primary) await AddToArchiveAsync(paths);
                else if (choice == ContentDialogResult.Secondary) await CreateArchiveAsync(paths);
                return;
            }
            await CreateArchiveAsync(paths);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't process the dropped items", ex.Message);
        }
    }

    /// <summary>Dropping files or folders onto an archive folder adds them at that exact path.</summary>
    private void EntryRow_DragOver(object sender, DragEventArgs e)
    {
        var row = (sender as FrameworkElement)?.DataContext as EntryRow;
        bool canAdd = !_busy && !_draggingOut && FindBox.Text.Trim().Length == 0
            && row?.Node is { IsFolder: true, UnsafeReason: null } && EditProblem() is null
            && e.DataView.Contains(StandardDataFormats.StorageItems);
        e.AcceptedOperation = canAdd ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (canAdd) e.DragUIOverride.Caption = $"Add to {row!.Node!.Name}";
        e.Handled = true;
    }

    private async void EntryRow_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var row = (sender as FrameworkElement)?.DataContext as EntryRow;
        if (_busy || _draggingOut || FindBox.Text.Trim().Length > 0
            || row?.Node is not { IsFolder: true, UnsafeReason: null } folder
            || EditProblem() is not null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (paths.Count > 0) await AddToArchiveAsync(paths, folder.FullPath);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, $"Couldn't add items to {folder.Name}", ex.Message);
        }
    }

    // ---------- Changing the open archive ----------

    /// <summary>Why the open archive can't be changed, or null when it can.</summary>
    private string? EditProblem() => _listing is null ? "No archive is open." : ArchiveEditor.WhyNotEditable(_listing);

    private string CurrentFolderPath => FindBox.Text.Trim().Length == 0 && _current is { } c ? c.FullPath : "";

    private async void AddIntoFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || EditProblem() is not null) return;
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        if (files is { Count: > 0 }) await AddToArchiveAsync(files.Select(f => f.Path).ToList());
    }

    private async void AddIntoFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || EditProblem() is not null) return;
        var folder = await PickFolderAsync();
        if (folder is not null) await AddToArchiveAsync(new List<string> { folder });
    }

    /// <summary>Adds files and folders into the folder being shown, after asking about anything they would replace.</summary>
    private async Task AddToArchiveAsync(IReadOnlyList<string> sources, string? targetFolder = null)
    {
        if (_listing is not { } listing || _busy) return;
        if (EditProblem() is { } problem)
        {
            ShowMessage(InfoBarSeverity.Informational, "This archive can't be changed", problem);
            return;
        }
        var into = targetFolder ?? CurrentFolderPath;
        if (!await PasswordForAddingAsync(listing)) return;

        var replaced = await Task.Run(() => ArchiveEditor.WouldReplace(listing, sources, into));
        if (replaced.Count > 0)
        {
            var names = string.Join("\n", replaced.Take(8).Select(n => "• " + n)) + (replaced.Count > 8 ? $"\n…and {replaced.Count - 8:N0} more" : "");
            if (!await ConfirmAsync($"Replace {replaced.Count:N0} {Plural(replaced.Count, "file")}?",
                    $"These are already in the archive and will be replaced:\n{names}", "Replace")) return;
        }

        var password = _password;
        await EditAsync("Adding…", (progress, token) =>
        {
            var result = ArchiveEditor.Add(listing, sources, into, password, progress, token);
            var text = $"{result.FilesAdded:N0} {Plural(result.FilesAdded, "file")} added ({ArchiveService.FormatBytes(result.BytesAdded)})";
            return result.Skipped.Count == 0 ? text
                : text + $". {result.Skipped.Count:N0} skipped, e.g. {result.Skipped[0].Path}: {result.Skipped[0].Reason}";
        });
    }

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_listing is not { } listing || _busy || EditProblem() is not null) return;
        var parent = CurrentFolderPath;
        var name = await AskNameAsync("New folder", "New folder", "Create");
        if (name is null) return;
        var password = _password;
        string created = "";
        await EditAsync("Creating the folder…", (_, token) =>
        {
            created = ArchiveEditor.NewFolder(listing, parent, name, password, token);
            return $"Folder {name} created";
        }, select: () => created);
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_listing is not { } listing || _busy || EditProblem() is not null) return;
        var selection = SelectedNodes();
        if (selection.Count != 1 || selection[0].UnsafeReason is not null) return;
        var node = selection[0];
        var newName = await AskNameAsync(node.IsFolder ? "Rename folder" : "Rename file", node.Name, "Rename");
        if (newName is null || newName == node.Name) return;
        var password = _password;
        var renamed = ArchivePaths.ParentOf(node.FullPath) is { Length: > 0 } p ? p + "/" + newName : newName;
        await EditAsync("Renaming…", (_, token) =>
        {
            ArchiveEditor.Rename(listing, node.FullPath, newName, password, token);
            return $"{node.Name} renamed to {newName}";
        }, select: () => renamed);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async Task DeleteSelectedAsync()
    {
        if (_listing is not { } listing || _busy || EditProblem() is not null) return;
        var selection = SelectedNodes().Where(n => n.UnsafeReason is null).ToList();
        if (selection.Count == 0) return;
        int files = selection.Sum(n => n.IsFolder ? n.FileCount : 1);
        var what = selection.Count == 1 ? selection[0].Name : $"{selection.Count:N0} items";
        if (!await ConfirmAsync($"Delete {what} from the archive?",
                $"{files:N0} {Plural(files, "file")} will be removed from {Path.GetFileName(listing.ArchivePath)}. This can't be undone.", "Delete")) return;

        var password = _password;
        var paths = selection.Select(n => n.FullPath).ToList();
        await EditAsync("Deleting…", (_, token) =>
        {
            ArchiveEditor.Delete(listing, paths, password, token);
            return $"{what} deleted";
        });
    }

    /// <summary>
    /// New files are encrypted like the ones already there, which needs the archive's own password. False when it
    /// isn't known or is wrong (already explained to the person).
    /// </summary>
    private async Task<bool> PasswordForAddingAsync(ArchiveListing listing)
    {
        if (!listing.Entries.Any(x => x.IsEncrypted)) return true;
        if (!await EnsurePasswordAsync()) return false;
        var pw = _password!;
        if (await Task.Run(() => ArchiveEditor.PasswordOpens(listing, pw))) return true;
        _password = null;
        ShowMessage(InfoBarSeverity.Error, "That password is wrong",
            "Files added with a different password would need two passwords to open. Try again with the archive's password.");
        return false;
    }

    /// <summary>
    /// Runs one change to the archive, then reads it again and goes back to the folder that was showing.
    /// <paramref name="work"/> returns the message to show when it worked. True when the change was made.
    /// </summary>
    private async Task<bool> EditAsync(string busyText, Func<IProgress<ExtractProgress>, CancellationToken, string> work, Func<string>? select = null)
    {
        if (_listing is not { } listing) return false;
        var folder = CurrentFolderPath;
        var password = _password;
        HideMessage();
        SetBusy(busyText);
        var token = NewToken();
        var progress = new Progress<ExtractProgress>(p => BusyText.Text = $"{busyText}  {ArchiveService.FormatBytes(p.BytesWritten)}   {p.CurrentEntry}");
        string? done = null;
        try
        {
            if (_thumbs is not null) await _thumbs.PauseAsync();   // lets go of the archive's file, which is about to be replaced
            done = await Task.Run(() => work(progress, token), token);
        }
        catch (OperationCanceledException)
        {
            ShowMessage(InfoBarSeverity.Informational, "Cancelled", "The archive was left as it was.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't change the archive", ex.Message);
        }
        finally
        {
            SetBusy(null);
        }

        await LoadAsync(listing.ArchivePath, password);
        if (_root is not null && ArchiveTree.FindFolder(_root, folder) is { } back && back != _root)
        {
            _current = back;
            Refresh();
        }
        if (select?.Invoke() is { Length: > 0 } path)
        {
            var row = _rows.FirstOrDefault(r => r.Node is { } n && string.Equals(n.FullPath, path, StringComparison.OrdinalIgnoreCase));
            if (row is not null)
            {
                FileList.SelectedItem = row;
                FileList.ScrollIntoView(row);
            }
        }
        if (done is not null) ShowMessage(InfoBarSeverity.Success, "Done", done);
        return done is not null;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string action)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>Asks for a file or folder name until it is one an archive can hold, or the person cancels.</summary>
    private async Task<string?> AskNameAsync(string title, string initial, string action)
    {
        var box = new TextBox { Text = initial };
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            var dot = initial.LastIndexOf('.');
            box.Select(0, dot > 0 ? dot : initial.Length);   // the name, not the extension, as in File Explorer
        };
        var problem = new TextBlock { Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 209, 52, 56)), TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(box);
        panel.Children.Add(problem);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        string? accepted = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try { accepted = ArchiveEditor.ValidateName(box.Text); }
            catch (ArgumentException ex)
            {
                problem.Text = ex.Message;
                args.Cancel = true;
            }
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? accepted : null;
    }

    private void EntryList_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (_listing is null) return;
        // Right-clicking a row that isn't selected acts on that row alone, as in File Explorer.
        if ((e.OriginalSource as FrameworkElement)?.DataContext is EntryRow { IsParent: false } row && !FileList.SelectedItems.Contains(row))
            FileList.SelectedItem = row;

        var selection = SelectedNodes();
        bool editable = !_busy && EditProblem() is null;
        var menu = new MenuFlyout();
        void Item(string text, string glyph, bool enabled, RoutedEventHandler click)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            item.Click += click;
            menu.Items.Add(item);
        }
        Item("Extract to…", "\uE896", !_busy, Extract_Click);
        Item("View", "\uE8A7", !_busy && selection.Count == 1 && !selection[0].IsFolder, View_Click);
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Rename…", "\uE8AC", editable && selection.Count == 1 && selection[0].UnsafeReason is null, Rename_Click);
        Item("Delete from archive", "\uE74D", editable && selection.Count > 0, Delete_Click);
        Item("New folder…", "\uE8F4", editable, NewFolder_Click);
        Item("Add files here…", "\uE8A5", editable, AddIntoFiles_Click);

        if (e.TryGetPosition(FileList, out var point))
            menu.ShowAt(FileList, new FlyoutShowOptions { Position = point });
        else
            menu.ShowAt(FileList);
        e.Handled = true;
    }

    // ---------- Dragging files out ----------

    private static string DragRoot => Path.Combine(AppBuild.TempFolder, "Drag");

    /// <summary>
    /// Offers the dragged rows as files. Nothing is extracted until they are dropped somewhere (delayed rendering):
    /// then they go to a scratch folder, through the same safety checks as Extract, and Explorer copies them from there.
    /// </summary>
    private void EntryList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var nodes = e.Items.OfType<EntryRow>().Where(r => r.Node is { UnsafeReason: null }).Select(r => r.Node!).ToList();
        if (_listing is not { } listing || _busy || nodes.Count == 0)
        {
            e.Cancel = true;
            return;
        }
        if (_password is null && nodes.SelectMany(n => n.IsFolder ? n.Descendants().Prepend(n) : new[] { n }).Any(n => n.IsEncrypted))
        {
            e.Cancel = true;
            ShowMessage(InfoBarSeverity.Informational, "These files need the password",
                "Use Extract To for password-protected files: it asks for the password first. After that, dragging works too.");
            return;
        }

        var options = new ExtractOptions
        {
            Password = _password,
            Only = nodes.Select(n => n.FullPath).ToList(),
            StripPrefix = FindBox.Text.Trim().Length == 0 ? _current?.FullPath : null,
            PropagateMarkOfTheWeb = _settings.KeepInternetMark,
        };
        _draggingOut = true;
        e.Data.RequestedOperation = DataPackageOperation.Copy;
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            DispatcherQueue.TryEnqueue(() => { _ = _thumbs?.PauseAsync(); });
            try
            {
                var folder = Path.Combine(DragRoot, Guid.NewGuid().ToString("N"));
                var result = await Task.Run(() => ArchiveService.Extract(listing.ArchivePath, folder, options));
                var items = new List<IStorageItem>();
                foreach (var dir in Directory.EnumerateDirectories(result.Destination))
                    items.Add(await StorageFolder.GetFolderFromPathAsync(dir));
                foreach (var file in Directory.EnumerateFiles(result.Destination))
                    items.Add(await StorageFile.GetFileFromPathAsync(file));
                request.SetData(items);
                // Explorer copies whatever came out, so anything missing has to be said here.
                if (result.AbortReason is not null || result.Skipped.Count > 0)
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (result.Skipped.Count > 0) _password = null;   // it may have been wrong: ask again next time
                        ShowMessage(InfoBarSeverity.Warning, "Some of the dragged files were left out",
                            result.AbortReason ?? string.Join("\n", result.Skipped.Take(5).Select(s => $"• {s.Path}: {s.Reason}"))
                                + (result.Skipped.Count > 5 ? $"\n…and {result.Skipped.Count - 5:N0} more." : ""));
                    });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DispatcherQueue.TryEnqueue(() => ShowMessage(InfoBarSeverity.Error, "Couldn't drag those files out", ex.Message));
            }
            finally
            {
                DispatcherQueue.TryEnqueue(() => { if (!_busy) _thumbs?.Resume(_password); });
                deferral.Complete();
            }
        });
    }

    private void EntryList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => _draggingOut = false;

    /// <summary>Scratch copies from earlier drags; Explorer has long finished copying them by the next day.</summary>
    private static void CleanOldDragFiles()
    {
        try
        {
            if (!Directory.Exists(DragRoot)) return;
            foreach (var dir in Directory.EnumerateDirectories(DragRoot))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) < DateTime.UtcNow.AddDays(-1)) Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
