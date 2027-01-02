using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Arca;

/// <summary>What is under the pointer when files are dropped.</summary>
internal sealed record DropSpot(uint Process)
{
    /// <summary>The folder the files will land in, only when Arca is certain of it.</summary>
    public string? Folder { get; init; }

    /// <summary>Arca may write in <see cref="Folder"/>. A protected one is left to File Explorer, which can ask for permission.</summary>
    public bool CanWrite { get; init; }

    /// <summary>The folder the window shows, which is likely on the same drive even when the files go elsewhere.</summary>
    public string? Shown { get; init; }

    public bool IsExplorer { get; init; }
    public bool IsArca { get; init; }
}

/// <summary>
/// Works out which folder a File Explorer window, or the desktop, would put dropped files in, so that Arca can write
/// there itself. Windows never tells a program this. When anything is unclear (the side panel, a file, a library, a phone,
/// another app) there is no folder, and the files go the ordinary way, through a temporary copy.
/// </summary>
internal static class DropTargetFinder
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);
    private const int ListItem = 50007, DataItem = 50029, List = 50008;

    public static DropSpot At(Point point)
    {
        var window = WindowFromPoint(point);
        GetWindowThreadProcessId(window, out var process);
        if (process == (uint)Environment.ProcessId) return new(process) { IsArca = true };
        var spot = new DropSpot(process) { IsExplorer = IsExplorer(process) };
        if (!spot.IsExplorer) return spot;

        // Not for long: File Explorer answers these questions, and it may be busy. On a thread of the kind that Windows
        // insists on for some of them (an STA).
        DropSpot? found = null;
        var asking = new Thread(() =>
        {
            try
            {
                var shown = ShownFolder(window);
                var folder = shown is null ? null : FolderAt(point, shown);
                found = spot with { Shown = shown, Folder = folder, CanWrite = folder is not null && CanWrite(folder) };
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or IOException or UnauthorizedAccessException or ArgumentException) { }
        }) { IsBackground = true, Name = "Drop folder" };
        asking.SetApartmentState(ApartmentState.STA);
        asking.Start();
        return asking.Join(Patience) && found is not null ? found : spot;
    }

    /// <summary>The process whose window is at <paramref name="point"/>.</summary>
    public static uint OwnerOf(Point point)
    {
        GetWindowThreadProcessId(WindowFromPoint(point), out var process);
        return process;
    }

    public static bool IsExplorer(uint process)
    {
        try
        {
            using var p = Process.GetProcessById((int)process);
            return p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    /// <summary>The folder whose files <paramref name="window"/> shows, when it is (part of) a list of files.</summary>
    private static string? ShownFolder(IntPtr window)
    {
        var view = IntPtr.Zero;
        for (var w = window; w != IntPtr.Zero && view == IntPtr.Zero; w = GetAncestor(w, 1 /* parent */))
            if (ClassOf(w) == "SHELLDLL_DefView") view = w;
        if (view == IntPtr.Zero) return null;
        if (ClassOf(GetAncestor(view, 2 /* root */)) is "Progman" or "WorkerW")
            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        // Each tab of each Explorer window is an entry here; the one that owns this very list is the right one.
        var windows = (IShellWindows)new ShellWindows();
        for (int i = 0; i < windows.Count; i++)
        {
            try
            {
                if (windows.Item(i) is not IServiceProvider services) continue;
                var service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");   // SID_STopLevelBrowser
                var browserId = typeof(IShellBrowser).GUID;
                if (services.QueryService(ref service, ref browserId, out var browser) != 0) continue;
                if (((IShellBrowser)browser).QueryActiveShellView(out var shown) != 0 || shown.GetWindow(out var handle) != 0 || handle != view) continue;
                var itemId = typeof(IShellItem).GUID;
                if (((IFolderView)shown).GetFolder(ref itemId, out var item) != 0) return null;
                // No such path for a library, a phone, a ZIP opened as a folder, Home and the like.
                if (((IShellItem)item).GetDisplayName(0x80058000 /* file system path */, out var path) != 0) return null;
                return Directory.Exists(path) ? path : null;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException) { }   // a window that is just closing
        }
        return null;
    }

    /// <summary>A drop on a folder's icon goes into that folder, and a drop on a program or a file may do anything.</summary>
    private static string? FolderAt(Point point, string shown)
    {
        var automation = (IUIAutomation)new CUIAutomation();
        if (automation.ElementFromPoint(point, out var element) != 0 || element is null) return null;
        automation.GetControlViewWalker(out var walker);
        for (int depth = 0; depth < 8 && element is not null; depth++)
        {
            element.GetCurrentPropertyValue(30003 /* control type */, out var type);
            switch (type as int?)
            {
                case List:
                    return shown;
                case ListItem or DataItem:
                    element.GetCurrentPropertyValue(30005 /* name */, out var name);
                    return name is string text ? SubFolder(shown, text) : null;
            }
            if (walker.GetParentElement(element, out element) != 0) return null;
        }
        return null;
    }

    private static string? SubFolder(string shown, string name)
    {
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var path = Path.Combine(shown, name);
        // Explorer hides extensions, so "report" may be the file report.docx next to a folder called report.
        return Directory.Exists(path) && !Directory.EnumerateFiles(shown, name + ".*").Any() ? path : null;
    }

    private static bool CanWrite(string folder)
    {
        try
        {
            using var _ = new FileStream(Path.Combine(folder, $".arca-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string ClassOf(IntPtr window)
    {
        var name = new char[64];
        return new string(name, 0, GetClassNameW(window, name, name.Length));
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint which);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr window, char[] name, int length);

    // ---------- The few Windows interfaces used above; methods Arca doesn't call only hold their place ----------

    [ComImport, Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")]
    private class ShellWindows;

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        int Count { get; }
        [return: MarshalAs(UnmanagedType.IDispatch)] object? Item([MarshalAs(UnmanagedType.Struct)] object index);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr window);
        void ContextSensitiveHelp(); void InsertMenusSB(); void SetMenuSB(); void RemoveMenusSB(); void SetStatusTextSB();
        void EnableModelessSB(); void TranslateAcceleratorSB(); void BrowseObject(); void GetViewStateStream(); void GetControlWindow(); void SendControlMsg();
        [PreserveSig] int QueryActiveShellView(out IShellView view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr window);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView
    {
        void GetCurrentViewMode(); void SetCurrentViewMode();
        [PreserveSig] int GetFolder(ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object folder);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(); void GetParent();
        [PreserveSig] int GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }

    [ComImport, Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
    private class CUIAutomation;

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void CompareElements(); void CompareRuntimeIds(); void GetRootElement(); void ElementFromHandle();
        [PreserveSig] int ElementFromPoint(Point point, out IUIAutomationElement? element);
        void GetFocusedElement(); void GetRootElementBuildCache(); void ElementFromHandleBuildCache(); void ElementFromPointBuildCache(); void GetFocusedElementBuildCache(); void CreateTreeWalker();
        void GetControlViewWalker(out IUIAutomationTreeWalker walker);
    }

    [ComImport, Guid("4042C624-389C-4AFC-A630-9DF854A541FC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTreeWalker
    {
        [PreserveSig] int GetParentElement(IUIAutomationElement element, out IUIAutomationElement? parent);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus(); void GetRuntimeId(); void FindFirst(); void FindAll(); void FindFirstBuildCache(); void FindAllBuildCache(); void BuildUpdatedCache();
        void GetCurrentPropertyValue(int property, [MarshalAs(UnmanagedType.Struct)] out object? value);
    }
}
