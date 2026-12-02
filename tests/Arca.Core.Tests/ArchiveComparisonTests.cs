using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class ArchiveComparisonTests
{
    private static ArchiveListing Listing(params ArchiveEntryInfo[] entries) => new()
    {
        ArchivePath = "archive.zip", Format = ArchiveFormat.Zip, Entries = entries, Warnings = [],
    };
    private static ArchiveEntryInfo File(string path, long size, long crc, DateTime? modified = null) =>
        new(path, false, size, size, false, modified, null, crc);
    private static ArchiveEntryInfo Folder(string path) => new(path, true, 0, 0, false, null, null);

    [Fact]
    public void Compares_paths_case_insensitively_and_normalizes_separators()
    {
        var result = ArchiveComparer.Compare(Listing(File("Docs\\Readme.txt", 5, 123)), Listing(File("docs/readme.txt", 5, 123)));
        Assert.Equal(1, result.SameCount);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void Reports_added_removed_and_changed_entries()
    {
        var result = ArchiveComparer.Compare(
            Listing(File("same.txt", 4, 10), File("changed.txt", 4, 11), File("removed.txt", 2, 12)),
            Listing(File("same.txt", 4, 10), File("changed.txt", 4, 99), File("added.txt", 2, 13)));
        Assert.Equal(1, result.SameCount);
        Assert.Equal(1, result.ChangedCount);
        Assert.Equal(1, result.OnlyInFirstCount);
        Assert.Equal(1, result.OnlyInSecondCount);
        Assert.Equal(3, result.Items.Count);
    }

    [Fact]
    public void Uses_timestamp_when_crc_is_unavailable()
    {
        var time = new DateTime(2026, 1, 1);
        var result = ArchiveComparer.Compare(Listing(File("a.txt", 4, 0, time)), Listing(File("a.txt", 4, 0, time.AddMinutes(1))));
        Assert.Equal(ArchiveDifferenceStatus.Changed, Assert.Single(result.Items).Status);
    }

    [Fact]
    public void Detects_file_folder_conflicts()
    {
        var result = ArchiveComparer.Compare(Listing(File("docs", 4, 1)), Listing(Folder("docs")));
        Assert.Equal(ArchiveDifferenceStatus.Changed, Assert.Single(result.Items).Status);
    }

    [Fact]
    public void Duplicate_paths_are_ambiguous()
    {
        var result = ArchiveComparer.Compare(Listing(File("a.txt", 1, 1), File("A.TXT", 1, 1)), Listing(File("a.txt", 1, 1)));
        Assert.Equal(ArchiveDifferenceStatus.Ambiguous, Assert.Single(result.Items).Status);
    }
}