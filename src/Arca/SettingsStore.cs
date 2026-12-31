using System.Text.Json;

namespace Arca;

/// <summary>Arca's few settings. Saved in %LOCALAPPDATA%\Arca\settings.json, which updates and uninstalls leave alone.</summary>
public sealed class ArcaSettings
{
    /// <summary>"System", "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Extract all: put several top-level items in a new folder named after the archive.</summary>
    public bool SmartFolder { get; set; } = true;

    /// <summary>Copy the archive's "downloaded from the internet" mark onto extracted files.</summary>
    public bool KeepInternetMark { get; set; } = true;

    /// <summary>Show Arca's entries in File Explorer's right-click menu.</summary>
    public bool ExplorerMenu { get; set; } = true;

    /// <summary>How the file list looks: "Details", "Medium" or "Large" (thumbnails).</summary>
    public string View { get; set; } = "Details";

    /// <summary>In Details, suggest thumbnails for folders that are mostly pictures. Closing the suggestion turns this off for good.</summary>
    public bool SuggestThumbnails { get; set; } = true;

    /// <summary>Folders whose archives are indexed for Porta's "Search inside archives" (Options › Search inside archives).</summary>
    public List<string> IndexedFolders { get; set; } = [];

    /// <summary>When the index last finished updating, so Arca refreshes it in the background at most every few hours.</summary>
    public DateTime? LastIndexedUtc { get; set; }
}

public static class SettingsStore
{
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arca");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static ArcaSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<ArcaSettings>(File.ReadAllText(FilePath)) ?? new ArcaSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new ArcaSettings();
    }

    /// <summary>Writes to a temporary file first, so a crash mid-save never leaves a broken settings file.</summary>
    public static void Save(ArcaSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
