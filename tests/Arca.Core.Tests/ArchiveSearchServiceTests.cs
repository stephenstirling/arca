using System.Text.Json;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class ArchiveSearchServiceTests
{
    private static ArchiveListing Listing(params ArchiveEntryInfo[] entries) => new()
    {
        ArchivePath = Path.Combine(Path.GetTempPath(), "photos.zip"),
        Format = ArchiveFormat.Zip,
        Entries = entries,
        Warnings = [],
        ArchiveSize = 4096,
    };

    [Fact]
    public void CreatesOneDocumentPerSafeFile()
    {
        var modified = new DateTime(2025, 4, 3, 2, 1, 0, DateTimeKind.Utc);
        var listing = Listing(
            new("photos/", true, 0, 0, false, null, null),
            new("photos\\portrait.JPG", false, 1200, 700, false, modified, null),
            new("notes/readme.txt", false, 80, 50, false, null, null));
        var documents = ArchiveSearchService.CreateDocuments(listing);
        Assert.Equal(2, documents.Count);
        Assert.Equal("portrait.JPG", documents[0].Name);
        Assert.Equal(".JPG", documents[0].Extension);
        Assert.Equal("photos/portrait.JPG", documents[0].EntryPath);
        Assert.Equal("ZIP", documents[0].Format);
        Assert.Equal(1200, documents[0].Size);
        Assert.Equal(700, documents[0].CompressedSize);
        Assert.Equal(modified, documents[0].LastModified);
        Assert.Equal(4096, documents[0].ArchiveSize);
        Assert.EndsWith("photos.zip::photos/portrait.JPG", documents[0].Id, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SkipsDirectoriesUnsafePathsAndMalformedPaths()
    {
        var listing = Listing(
            new("folder/", true, 0, 0, false, null, null),
            new("../outside.txt", false, 20, 10, false, null, "Path escapes archive"),
            new("folder/../../outside.txt", false, 20, 10, false, null, null),
            new("folder//empty.txt", false, 20, 10, false, null, null),
            new("/rooted.txt", false, 20, 10, false, null, null),
            new(@"C:\\Windows\\system.ini", false, 20, 10, false, null, null),
            new("file.txt:secret", false, 20, 10, false, null, null),
            new("", false, 20, 10, false, null, null));
        Assert.Empty(ArchiveSearchService.CreateDocuments(listing));
    }

    [Fact]
    public void ExportsVersionedCamelCaseJsonWithoutUnsafeEntries()
    {
        var json = ArchiveSearchService.SerializeExport(Listing(
            new("folder/", true, 0, 0, false, null, null),
            new("folder/notes.txt", false, 128, 64, false, null, null),
            new("../outside.txt", false, 999, 1, false, null, "Unsafe path")), maxDocuments: 1);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("ZIP", root.GetProperty("format").GetString());
        var entry = Assert.Single(root.GetProperty("entries").EnumerateArray());
        Assert.Equal("notes.txt", entry.GetProperty("name").GetString());
        Assert.Equal("folder/notes.txt", entry.GetProperty("entryPath").GetString());
        Assert.Equal(128, entry.GetProperty("size").GetInt64());
        Assert.False(entry.TryGetProperty("unsafeReason", out _));
    }

    [Fact]
    public void RespectsDocumentLimit()
    {
        var listing = Listing(
            new("one.txt", false, 1, 1, false, null, null),
            new("two.txt", false, 1, 1, false, null, null));
        var documents = ArchiveSearchService.CreateDocuments(listing, maxDocuments: 1);
        Assert.Single(documents);
        Assert.Equal("one.txt", documents[0].Name);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1_000_001)]
    public void RejectsInvalidDocumentLimits(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ArchiveSearchService.CreateDocuments(Listing(), limit));
    }
}
