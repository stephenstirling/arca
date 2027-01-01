namespace Arca.Core;

/// <summary>One registry value under HKEY_CURRENT_USER. An empty <see cref="Name"/> is the key's default value.</summary>
public sealed record RegistryEntry(string Key, string Name, string Value);

/// <summary>
/// What Arca writes so Windows offers it for archives: in "Open with", and under Settings → Default apps.
/// Everything is per user (HKCU), so no administrator prompt. Windows 11 never lets an app make itself the
/// default; registering only puts Arca on the list the user chooses from.
/// </summary>
public static class FileAssociations
{
    public const string ProgId = "Arca.Archive";
    public const string RegisteredName = "Arca";
    public const string ExeName = "Arca.exe";

    public const string ProgIdKey = @"Software\Classes\" + ProgId;
    public const string ApplicationKey = @"Software\Classes\Applications\" + ExeName;
    public const string CapabilitiesKey = @"Software\Arca\Capabilities";
    public const string RegisteredApplicationsKey = @"Software\RegisteredApplications";
    public const string ShellExecutableKey = @"Software\Arca\Shell";

    /// <summary>Only formats <see cref="ArchiveFormats.CanRead"/> accepts: offering Arca for a file it then refuses would be worse than not offering it.</summary>
    public static readonly IReadOnlyList<string> Extensions =
    [
        ".zip", ".zipx", ".7z", ".rar", ".ace",
        ".tar", ".gz", ".tgz", ".bz2", ".tbz", ".tbz2", ".xz", ".txz", ".zst", ".tzst", ".iso", ".udf", ".cab",
    ];

    /// <summary>What the Open window shows as archives: the same types, and every part of an archive in several parts.</summary>
    public static readonly IReadOnlyList<string> OpenPatterns =
        [.. Extensions.Select(e => "*" + e), "*.0??", "*.z0?", "*.z1?", "*.r0?", "*.r1?"];

    public static string OpenWithProgidsKey(string extension) => $@"Software\Classes\{extension}\OpenWithProgids";

    /// <summary>The values to write for the Arca.exe at <paramref name="exePath"/> (a full path).</summary>
    public static IReadOnlyList<RegistryEntry> Plan(string exePath)
    {
        string command = $"\"{exePath}\" \"%1\"";
        string icon = $"\"{exePath}\",0";

        var entries = new List<RegistryEntry>
        {
            new(ProgIdKey, "", "Archive"),
            new(ProgIdKey + @"\DefaultIcon", "", icon),
            new(ProgIdKey + @"\shell\open\command", "", command),

            new(ApplicationKey, "FriendlyAppName", RegisteredName),
            new(ApplicationKey + @"\DefaultIcon", "", icon),
            new(ApplicationKey + @"\shell\open\command", "", command),

            new(CapabilitiesKey, "ApplicationName", RegisteredName),
            new(CapabilitiesKey, "ApplicationDescription", "Open, test and extract ZIP/ZIPX, 7z, RAR, ACE, TAR, Zstandard, ISO/UDF images and CAB files."),
            new(CapabilitiesKey, "ApplicationIcon", icon),
            new(RegisteredApplicationsKey, RegisteredName, CapabilitiesKey),
        };
        foreach (var ext in Extensions)
        {
            entries.Add(new(OpenWithProgidsKey(ext), ProgId, ""));
            entries.Add(new(ApplicationKey + @"\SupportedTypes", ext, ""));
            entries.Add(new(CapabilitiesKey + @"\FileAssociations", ext, ProgId));
        }
        return entries;
    }

    /// <summary>
    /// The right-click menu entries in File Explorer, which run Arca with a verb and one path (Explorer starts one
    /// Arca per selected item; Arca gathers them into one window). An "Arca" submenu on archives, a "Compress with Arca"
    /// submenu (Add to archive, Create ZIP, Create 7z) on every file and folder and, when Porta is installed, "Search this
    /// name in Porta": the same commands as the modern menu. On Windows 11 these sit under "Show more options". They need no certificate
    /// trust, so they are what everyone gets by default.
    /// </summary>
    public static IReadOnlyList<RegistryEntry> ContextMenuPlan(string exePath, bool portaInstalled = false)
    {
        string icon = $"\"{exePath}\",0";
        string Run(string verb) => $"\"{exePath}\" {verb} \"%1\"";
        var entries = new List<RegistryEntry>();

        foreach (var ext in Extensions)
        {
            var menu = ArchiveMenuKey(ext);
            entries.Add(new(menu, "MUIVerb", "Arca"));
            entries.Add(new(menu, "Icon", icon));
            entries.Add(new(menu, "SubCommands", ""));
            AddVerb(menu + @"\shell\1ExtractHere", "Extract here", Run("e"));
            AddVerb(menu + @"\shell\2ExtractTo", "Extract to a folder", Run("x"));
            AddVerb(menu + @"\shell\3Open", "Open in Arca", $"\"{exePath}\" \"%1\"", multi: false);
        }
        foreach (var menu in CompressMenuKeys)
        {
            entries.Add(new(menu, "MUIVerb", "Compress with Arca"));
            entries.Add(new(menu, "Icon", icon));
            entries.Add(new(menu, "SubCommands", ""));
            AddVerb(menu + @"\shell\1Add", "Add to archive…", Run("a"));
            AddVerb(menu + @"\shell\2Zip", "Create ZIP", Run("zip"));
            AddVerb(menu + @"\shell\37z", "Create 7z", Run("7z"));
        }
        if (portaInstalled)
        {
            foreach (var key in PortaSearchKeys)
            {
                AddVerb(key, "Search this name in Porta", $"\"{exePath}\" {PortaSearch.Switch} \"%1\"", multi: false);
                // One name to search for: Explorer hides it for a multi-selection.
                entries.Add(new(key, "MultiSelectModel", "Single"));
            }
        }
        return entries;

        void AddVerb(string key, string text, string command, bool multi = true)
        {
            entries.Add(new(key, "MUIVerb", text));
            entries.Add(new(key, "Icon", icon));
            // "Player" lifts Explorer's 15-item limit on how many selected files a static verb runs for.
            if (multi) entries.Add(new(key, "MultiSelectModel", "Player"));
            entries.Add(new(key + @"\command", "", command));
        }
    }

    /// <summary>The drop handler's class id; must match DropId in src/Arca.Shell/ArchiveDropHandler.cpp.</summary>
    public const string DropHandlerClsid = "{71F39F42-2A4B-4B8C-916E-7C3B4A881112}";

    /// <summary>The archive types files can be dropped onto in File Explorer: the ones Arca can change in place.</summary>
    public static readonly IReadOnlyList<string> DropExtensions = [".zip", ".7z", ".tar"];

    private const string DropHandlerClassKey = @"Software\Classes\CLSID\" + DropHandlerClsid;

    /// <summary>
    /// Dropping files onto an archive in File Explorer adds them to it: ArcaShell.dll's drop handler, registered per
    /// user as a classic in-proc server (packaged manifests have no drop-handler extension). It is attached to Arca's
    /// own file type and, through SystemFileAssociations, to the archive types it can change, so it also works where
    /// another program is the default, as long as that program has no drop handler of its own (Windows' ZIP folders do,
    /// and theirs wins).
    /// </summary>
    public static IReadOnlyList<RegistryEntry> DropHandlerPlan(string shellDllPath)
    {
        var entries = new List<RegistryEntry>
        {
            new(DropHandlerClassKey, "", "Arca: add files dropped onto an archive"),
            new(DropHandlerClassKey + @"\InprocServer32", "", shellDllPath),
            new(DropHandlerClassKey + @"\InprocServer32", "ThreadingModel", "Apartment"),
            new(ProgIdKey + @"\shellex\DropHandler", "", DropHandlerClsid),
        };
        foreach (var ext in DropExtensions)
            entries.Add(new(SystemDropHandlerKey(ext), "", DropHandlerClsid));
        return entries;
    }

    /// <summary>Everything <see cref="DropHandlerPlan"/> writes, for turning it off.</summary>
    public static IReadOnlyList<string> DropHandlerKeys =>
        [DropHandlerClassKey, ProgIdKey + @"\shellex\DropHandler", .. DropExtensions.Select(SystemDropHandlerKey)];

    private static string SystemDropHandlerKey(string extension) => $@"Software\Classes\SystemFileAssociations\{extension}\shellex\DropHandler";

    /// <summary>Registry keys of the registry-based context menu, removed once the modern menu is registered.</summary>
    public static IReadOnlyList<string> LegacyContextMenuKeys =>
        [.. Extensions.Select(ArchiveMenuKey), .. CompressMenuKeys, .. PortaSearchKeys, .. ObsoleteContextMenuKeys];

    public static IReadOnlyList<string> ContextMenuKeys =>
        [.. LegacyContextMenuKeys, .. DropHandlerKeys, ShellExecutableKey];

    /// <summary>SystemFileAssociations, so the submenu shows whichever program the person made the default for that type.</summary>
    private static string ArchiveMenuKey(string extension) => $@"Software\Classes\SystemFileAssociations\{extension}\shell\Arca";

    /// <summary>The "Compress with Arca" submenu on every file and folder.</summary>
    private static readonly string[] CompressMenuKeys =
    [
        @"Software\Classes\*\shell\ArcaCompress",
        @"Software\Classes\Directory\shell\ArcaCompress",
    ];

    private static readonly string[] PortaSearchKeys =
    [
        @"Software\Classes\*\shell\ArcaPorta",
        @"Software\Classes\Directory\shell\ArcaPorta",
    ];

    /// <summary>Entries earlier versions wrote (a lone "Add to archive with Arca…"), removed on every start so they don't repeat the submenu.</summary>
    public static readonly IReadOnlyList<string> ObsoleteContextMenuKeys =
    [
        @"Software\Classes\*\shell\ArcaAdd",
        @"Software\Classes\Directory\shell\ArcaAdd",
    ];
}
