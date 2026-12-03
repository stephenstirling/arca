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
