using System.ComponentModel;
using Arca.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Arca;

/// <summary>One line in the file list: a file, a folder, or ".." (up one level).</summary>
public sealed class EntryRow : INotifyPropertyChanged
{
    private EntryRow() { }

    public static EntryRow Up() => new()
    {
        IsParent = true,
        Name = "..",
        TypeText = ShellInfo.TypeName("", folder: true),
        Icon = ShellInfo.Icon("", folder: true),
        ToolTip = "Up one level",
    };

    public static EntryRow From(ArchiveNode node, bool showFullPath = false)
    {
        bool folder = node.IsFolder;
        return new EntryRow
        {
            Node = node,
            Name = showFullPath && node.UnsafeReason is null ? node.FullPath.Replace('/', '\\') : node.Name,
            SizeText = node.Size.ToString("N0"),
            PackedText = node.PackedSize.ToString("N0"),
            TypeText = ShellInfo.TypeName(node.Name, folder),
            ModifiedText = node.Modified?.ToString("g") ?? "",
            CrcText = folder || node.Crc == 0 ? "" : ((uint)node.Crc).ToString("X8"),
            Icon = ShellInfo.Icon(node.Name, folder),
            LockVisibility = node.IsEncrypted ? Visibility.Visible : Visibility.Collapsed,
            WarnVisibility = node.UnsafeReason is not null ? Visibility.Visible : Visibility.Collapsed,
            ToolTip = node.FullPath.Replace('/', '\\')
                    + (node.UnsafeReason is not null ? "\nUnsafe name, will not be extracted: " + node.UnsafeReason
                       : node.IsEncrypted ? "\nPassword-protected" : ""),
        };
    }

    public ArchiveNode? Node { get; private init; }
    public bool IsParent { get; private init; }
    public bool IsFolder => IsParent || (Node?.IsFolder ?? false);

    public string Name { get; private init; } = "";
    public string SizeText { get; private init; } = "";
    public string PackedText { get; private init; } = "";
    public string TypeText { get; private init; } = "";
    public string ModifiedText { get; private init; } = "";
    public string CrcText { get; private init; } = "";
    public ImageSource? Icon { get; private init; }
    public Visibility LockVisibility { get; private init; } = Visibility.Collapsed;
    public Visibility WarnVisibility { get; private init; } = Visibility.Collapsed;
    public string ToolTip { get; private init; } = "";

    /// <summary>What screen readers call the row.</summary>
    public override string ToString() => Name;

    // ---------- Only used by the thumbnail views ----------

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The thumbnail, only while the row is on or near the screen.</summary>
    public ImageSource? Thumb { get; private set; }

    /// <summary>A small line under the name: why there is no thumbnail.</summary>
    public string Note { get; private set; } = "";
    public string BadgeGlyph { get; private set; } = "";
    public Visibility BadgeVisibility => BadgeGlyph.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public int NameLines => Note.Length > 0 ? 1 : 2;
    public double ThumbOpacity => Thumb is null ? 0 : 1;
    public Visibility IconVisibility => Thumb is null && !IsLoading ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LoadingVisibility => IsLoading ? Visibility.Visible : Visibility.Collapsed;
    public bool IsLoading { get; private set; }

    public void ShowThumb(ImageSource? thumb, bool loading = false, string note = "", string badge = "")
    {
        if (ReferenceEquals(thumb, Thumb) && loading == IsLoading && note == Note && badge == BadgeGlyph) return;
        (Thumb, IsLoading, Note, BadgeGlyph) = (thumb, loading, note, badge);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // all of the above at once
    }
}
