namespace Arca.Core;

/// <summary>
/// Self-extracting archives: 7-Zip's own extractor program (7z.sfx, from the official 7-Zip installer; see
/// third-party/7-Zip/README.md) with a 7z archive appended. Running the .exe asks where to put the files and
/// extracts them, so the person receiving it needs no archive program.
/// </summary>
public static class SelfExtractor
{
    /// <summary>Where the release puts the extractor program: beside 7za.exe in the "7-Zip" folder.</summary>
    public static string DefaultModulePath => Path.Combine(AppContext.BaseDirectory, "7-Zip", "7z.sfx");

    /// <summary>Why a self-extracting archive can't be made with these settings, or null when it can.</summary>
    public static string? WhyNot(CreateOptions options, string target)
    {
        if (options.Format != CreateFormat.SevenZip)
            return "Self-extracting archives are made as 7Z. Choose 7Z.";
        if (options.VolumeSizeBytes > 0)
            return "A self-extracting archive can't be split into parts.";
        if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return "A self-extracting archive is a program, so its name must end in .exe.";
        if (!File.Exists(options.SfxModulePath ?? DefaultModulePath))
            return "Arca's copy of 7-Zip's extractor (7-Zip\\7z.sfx) is missing, so it can't make self-extracting archives. Reinstalling Arca from Integra puts it back.";
        return null;
    }

    /// <summary>
    /// Writes <paramref name="module"/> followed by <paramref name="archive"/> to <paramref name="output"/>, a new
    /// file. The extractor finds its archive by reading itself, so nothing else needs to be recorded.
    /// </summary>
    public static void Build(string module, string archive, string output, CancellationToken cancellationToken = default)
    {
        using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        foreach (var part in new[] { module, archive })
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var source = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read);
            source.CopyTo(target);
        }
    }
}
