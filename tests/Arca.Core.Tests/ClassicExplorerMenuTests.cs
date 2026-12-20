using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>The "Show more options" menu, which everyone gets without trusting a certificate: the same commands as the modern menu.</summary>
public class ClassicExplorerMenuTests
{
    private const string Exe = @"C:\Users\me\AppData\Local\Integra\apps\arca\0.5.0\Arca.exe";

    [Theory]
    [InlineData(@"Software\Classes\*\shell\ArcaCompress")]
    [InlineData(@"Software\Classes\Directory\shell\ArcaCompress")]
    public void Files_and_folders_get_add_create_zip_and_create_7z(string menu)
    {
        var plan = FileAssociations.ContextMenuPlan(Exe);
        Assert.Contains(new RegistryEntry(menu, "MUIVerb", "Compress with Arca"), plan);
        Assert.Contains(new RegistryEntry(menu + @"\shell\1Add\command", "", $"\"{Exe}\" a \"%1\""), plan);
        Assert.Contains(new RegistryEntry(menu + @"\shell\2Zip\command", "", $"\"{Exe}\" zip \"%1\""), plan);
        Assert.Contains(new RegistryEntry(menu + @"\shell\37z\command", "", $"\"{Exe}\" 7z \"%1\""), plan);
    }

    [Fact]
    public void Porta_search_is_offered_only_when_porta_is_installed_and_for_one_item()
    {
        Assert.DoesNotContain(FileAssociations.ContextMenuPlan(Exe), e => e.Key.Contains("ArcaPorta"));

        var plan = FileAssociations.ContextMenuPlan(Exe, portaInstalled: true);
        foreach (var key in new[] { @"Software\Classes\*\shell\ArcaPorta", @"Software\Classes\Directory\shell\ArcaPorta" })
        {
            Assert.Contains(new RegistryEntry(key + @"\command", "", $"\"{Exe}\" --porta-search \"%1\""), plan);
            Assert.Contains(new RegistryEntry(key, "MultiSelectModel", "Single"), plan);
            Assert.DoesNotContain(new RegistryEntry(key, "MultiSelectModel", "Player"), plan);
        }
    }

    [Fact]
    public void Every_entry_is_removed_with_the_menu_including_older_versions_entries()
    {
        var plan = FileAssociations.ContextMenuPlan(Exe, portaInstalled: true);
        Assert.All(plan, e => Assert.Contains(FileAssociations.LegacyContextMenuKeys, k => e.Key.StartsWith(k, StringComparison.Ordinal)));
        Assert.All(FileAssociations.ObsoleteContextMenuKeys, k => Assert.Contains(k, FileAssociations.LegacyContextMenuKeys));
        Assert.DoesNotContain(plan, e => FileAssociations.ObsoleteContextMenuKeys.Any(k => e.Key.StartsWith(k, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(@"C:\Photos\Holiday 2026.zip", false, "Holiday 2026")]
    [InlineData(@"C:\Photos\report.final.docx", false, "report.final")]
    [InlineData(@"C:\Photos\.gitignore", false, ".gitignore")]
    [InlineData(@"C:\Photos\My.Folder", true, "My.Folder")]
    [InlineData(@"C:\Photos\My.Folder\", true, "My.Folder")]
    public void Porta_searches_for_the_name_without_the_extension(string path, bool isDirectory, string term)
    {
        Assert.Equal(term, PortaSearch.TermFor(path, isDirectory));
    }

    [Fact]
    public void Porta_link_encodes_the_name()
    {
        Assert.Equal("stirling-porta://search?q=Caf%C3%A9%20%26%20bar%3F", PortaSearch.UriFor("Café & bar?"));
        Assert.Null(PortaSearch.UriFor("  "));
    }
}
