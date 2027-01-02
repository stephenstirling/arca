using System.Runtime.InteropServices;
using Arca.Core;

namespace Arca;

/// <summary>
/// Windows' own Open window, showing archives to start with and "All files" in the list of types. (WinUI's picker can't name
/// its types, nor offer all files next to them.)
/// </summary>
internal static class OpenArchiveDialog
{
    /// <summary>The chosen file, or null when nothing was chosen.</summary>
    public static string? Show(IntPtr owner)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialog();
        var types = new[]
        {
            new FileType { Name = "Archives", Pattern = string.Join(";", FileAssociations.OpenPatterns) },
            new FileType { Name = "All files", Pattern = "*.*" },
        };
        dialog.SetFileTypes((uint)types.Length, types);
        dialog.GetOptions(out var options);
        dialog.SetOptions(options | 0x40 /* only files on disk */ | 0x1000 /* that exist */);
        if (dialog.Show(owner) != 0) return null;
        dialog.GetResult(out var item);
        return item.GetDisplayName(0x80058000 /* file system path */, out var path) == 0 ? path : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileType
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Pattern;
    }

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialog;

    // Methods Arca doesn't call only hold their place.
    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray)] FileType[] types);
        void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(); void SetFolder(); void GetFolder(); void GetCurrentSelection(); void SetFileName(); void GetFileName();
        void SetTitle(); void SetOkButtonLabel(); void SetFileNameLabel();
        void GetResult(out IShellItem item);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(); void GetParent();
        [PreserveSig] int GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }
}
