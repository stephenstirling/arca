using System.Runtime.InteropServices;
using Arca.Core;
using Microsoft.Win32;

namespace Arca;

/// <summary>
/// Writes <see cref="FileAssociations.Plan"/> to the registry. Integra installs each version into its own folder and runs
/// <c>Arca.exe --register</c> to point Windows at it; every start does the same, in case that didn't happen.
/// </summary>
internal static class Associations
{
    /// <summary>
    /// Registers this Arca.exe, unless Integra lists another copy as the installed one. Best-effort: a failure (false)
    /// leaves Arca working, just not offered by Windows.
    /// </summary>
    public static bool Register()
    {
        var exe = Environment.ProcessPath;
        if (exe is null || AppBuild.IsTestBuild) return false;   // Windows keeps pointing at the installed Arca
        if (!InstalledCopy.MayRegister(exe)) return false;
        try
        {
            // "Open with" first: the rest can take longer (the modern menu starts PowerShell).
            bool changed = Write(FileAssociations.Plan(exe));
            var settings = SettingsStore.Load();
            var plan = new List<RegistryEntry>();
            if (settings.ExplorerMenu)
            {
                plan.Add(new RegistryEntry(FileAssociations.ShellExecutableKey, "Executable", exe));
                // The registry menu ("Show more options") is the default and needs no certificate trust. Only where someone
                // already trusted Arca's certificate (as older versions asked) does the modern menu replace it.
                var alreadyRegistered = SparsePackage.IsRegisteredHere;
                if (SparsePackage.EnsureRegistered())
                {
                    changed |= RemoveLegacyExplorerMenu() | !alreadyRegistered;
                }
                else
                {
                    bool porta;
                    using (var protocol = Registry.CurrentUser.OpenSubKey(PortaSearch.ProtocolKey)) porta = protocol is not null;
                    plan.AddRange(FileAssociations.ContextMenuPlan(exe, porta));
                    // Take away what this start doesn't write: an older version's entries, Porta's search once Porta is gone.
                    var current = plan.Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var key in FileAssociations.LegacyContextMenuKeys.Where(k => !current.Any(c => c.StartsWith(k, StringComparison.OrdinalIgnoreCase))))
                    {
                        using (var existing = Registry.CurrentUser.OpenSubKey(key)) changed |= existing is not null;
                        Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
                    }
                }
                SendToIntegration.Register(exe);
                // Drop files onto an archive in Explorer to add them (ArcaShell.dll ships beside Arca.exe).
                var shellDll = Path.Combine(Path.GetDirectoryName(exe)!, "ArcaShell.dll");
                if (File.Exists(shellDll)) plan.AddRange(FileAssociations.DropHandlerPlan(shellDll));
            }
            else
            {
                changed |= RemoveExplorerMenu();
                if (SparsePackage.HasRegistrationMarker) SparsePackage.Unregister();
                SendToIntegration.Unregister();
            }
            changed |= Write(plan);
            // Explorer caches associations; without this the new entry appears only after sign-out.
            if (changed) NotifyShell();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Writes the values that aren't there yet; true when there were any.</summary>
    private static bool Write(IReadOnlyList<RegistryEntry> entries)
    {
        bool changed = false;
        foreach (var entry in entries)
        {
            using var key = Registry.CurrentUser.CreateSubKey(entry.Key, writable: true);
            if (key.GetValue(entry.Name) as string == entry.Value) continue;
            key.SetValue(entry.Name, entry.Value, RegistryValueKind.String);
            changed = true;
        }
        return changed;
    }

    /// <summary>Removes the previous registry-based menu entries, leaving the sparse-package integration intact.</summary>
    private static bool RemoveLegacyExplorerMenu()
    {
        bool removed = false;
        foreach (var key in FileAssociations.LegacyContextMenuKeys)
        {
            using (var existing = Registry.CurrentUser.OpenSubKey(key)) removed |= existing is not null;
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
        return removed;
    }

    /// <summary>Takes Arca out of File Explorer's right-click menu; true when there was something to remove.</summary>
    public static bool RemoveExplorerMenu()
    {
        bool removed = false;
        foreach (var key in FileAssociations.ContextMenuKeys)
        {
            using (var existing = Registry.CurrentUser.OpenSubKey(key)) removed |= existing is not null;
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
        return removed;
    }

    /// <summary>Applies the Explorer-menu setting now, rather than at the next start.</summary>
    public static void ApplyExplorerMenu(bool on)
    {
        if (AppBuild.IsTestBuild) return;
        try
        {
            if (on) Register();
            else
            {
                RemoveExplorerMenu();
                SparsePackage.Unregister();
                SendToIntegration.Unregister();
                // The sparse package, not just registry verbs, changes Explorer's cached menu.
                NotifyShell();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
        }
    }

    /// <summary>Removes everything <see cref="Register"/> wrote. Leaves the user's own default choice alone, which Windows owns.</summary>
    public static void Unregister()
    {
        if (AppBuild.IsTestBuild) return;   // what is registered is the installed Arca's
        var hkcu = Registry.CurrentUser;
        RemoveExplorerMenu();
        SendToIntegration.Unregister();
        hkcu.DeleteSubKeyTree(FileAssociations.ProgIdKey, throwOnMissingSubKey: false);
        hkcu.DeleteSubKeyTree(FileAssociations.ApplicationKey, throwOnMissingSubKey: false);
        hkcu.DeleteSubKeyTree(FileAssociations.CapabilitiesKey, throwOnMissingSubKey: false);
        using (var arca = hkcu.OpenSubKey(@"Software\Arca"))
        {
            bool empty = arca is not null && arca.SubKeyCount == 0 && arca.ValueCount == 0;
            if (empty) hkcu.DeleteSubKey(@"Software\Arca", throwOnMissingSubKey: false);
        }
        using (var registered = hkcu.OpenSubKey(FileAssociations.RegisteredApplicationsKey, writable: true))
            registered?.DeleteValue(FileAssociations.RegisteredName, throwOnMissingValue: false);
        foreach (var ext in FileAssociations.Extensions)
        {
            using var key = hkcu.OpenSubKey(FileAssociations.OpenWithProgidsKey(ext), writable: true);
            key?.DeleteValue(FileAssociations.ProgId, throwOnMissingValue: false);
        }
        SparsePackage.Unregister();   // last: it starts PowerShell, and Integra allows an uninstall only so long
        NotifyShell();
    }

    /// <summary>The Default apps page for Arca, where the user picks it for each archive type.</summary>
    public static Uri DefaultAppsPage => new($"ms-settings:defaultapps?registeredAppUser={FileAssociations.RegisteredName}");

    private const int ShcneAssocChanged = 0x08000000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private static void NotifyShell() => SHChangeNotify(ShcneAssocChanged, 0, IntPtr.Zero, IntPtr.Zero);
}
