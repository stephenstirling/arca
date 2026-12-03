using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Arca;

/// <summary>
/// Adds a per-user shortcut to the Windows Send to folder. Explorer appends every selected filesystem
/// path to the shortcut target, so the existing "a" shell request handles multi-selection and opens
/// Arca's normal create-archive dialog.
/// </summary>
internal static class SendToIntegration
{
    private const string ShortcutName = "Create archive with Arca.lnk";
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ShellLinkInterface = new("000214F9-0000-0000-C000-000000000046");
    private const uint ClsctxInprocServer = 1;

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int maxPath, IntPtr findData, uint flags);
        void GetIDList(out IntPtr itemIdList);
        void SetIDList(IntPtr itemIdList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int maxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder directory, int maxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder arguments, int maxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCommand);
        void SetShowCmd(int showCommand);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder iconPath, int maxPath, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [DllImport("ole32.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void CoCreateInstance(
        [In] ref Guid classId,
        IntPtr outer,
        uint context,
        [In] ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellLinkW instance);

    private static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.SendTo), ShortcutName);

    /// <summary>Creates or refreshes the shortcut so it always targets the Arca copy that is running now.</summary>
    public static void Register(string executable)
    {
        IShellLinkW? link = null;
        try
        {
            var classId = ShellLinkClass;
            var interfaceId = ShellLinkInterface;
            CoCreateInstance(ref classId, IntPtr.Zero, ClsctxInprocServer, ref interfaceId, out link);

            link.SetPath(Path.GetFullPath(executable));
            link.SetArguments("a");
            link.SetWorkingDirectory(Path.GetDirectoryName(Path.GetFullPath(executable))!);
            link.SetDescription("Create a ZIP, 7z, or other archive with Arca");
            link.SetIconLocation(Path.GetFullPath(executable), 0);

            ((IPersistFile)link).Save(ShortcutPath, true);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            // Send to is optional. A permissions or shell failure must not prevent Arca from starting.
        }
        finally
        {
            if (link is not null && Marshal.IsComObject(link))
                Marshal.FinalReleaseComObject(link);
        }
    }

    /// <summary>Removes only Arca's own shortcut, leaving every other Send to item untouched.</summary>
    public static void Unregister()
    {
        try { File.Delete(ShortcutPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
