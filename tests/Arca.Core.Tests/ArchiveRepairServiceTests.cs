using System.IO.Compression;
using System.Text;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class ArchiveRepairServiceTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-repair-tests-" + Guid.NewGuid().ToString("N"));

    public ArchiveRepairServiceTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }

    private string MakeZip()
    {
        var path = Path.Combine(_work, "source.zip");
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        Add(zip, "root.txt", "root content");
        Add(zip, "photos/one.txt", "nested content");
        return path;
    }

    private static void Add(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
        writer.Write(content);
    }

    [Fact]
    public void Recovers_a_valid_archive_to_a_separate_zip_and_preserves_paths()
    {
        var source = MakeZip();
        var output = Path.Combine(_work, "source.repaired.zip");

        var result = ArchiveRepairService.RepairToZip(source, output);

        Assert.Equal(2, result.FilesRecovered);
        Assert.Empty(result.Skipped);
        Assert.True(File.Exists(source));
        var listing = ArchiveService.List(output);
        Assert.Contains(listing.Entries, e => e.Path == "root.txt");
        Assert.Contains(listing.Entries, e => e.Path == "photos/one.txt");
        Assert.True(ArchiveService.Test(output).AllGood);
    }

    [Fact]
    public void Omits_a_checksum_damaged_entry_and_recovers_the_healthy_entries()
    {
        var source = Path.Combine(_work, "damaged.zip");
        using (var stream = File.Create(source))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("damaged.txt", CompressionLevel.NoCompression).Open(), Encoding.UTF8))
                writer.Write("this entry will be corrupted");
            using (var writer = new StreamWriter(zip.CreateEntry("healthy.txt", CompressionLevel.NoCompression).Open(), Encoding.UTF8))
                writer.Write("this entry is fine");
        }

        var bytes = File.ReadAllBytes(source);
        var nameLength = BitConverter.ToUInt16(bytes, 26);
        var extraLength = BitConverter.ToUInt16(bytes, 28);
        var dataOffset = 30 + nameLength + extraLength;
        bytes[dataOffset] ^= 0x20;
        File.WriteAllBytes(source, bytes);

        var output = Path.Combine(_work, "damaged.repaired.zip");
        var result = ArchiveRepairService.RepairToZip(source, output);

        Assert.Equal(1, result.FilesRecovered);
        Assert.Contains(result.Skipped, s => s.Path == "damaged.txt");
        var listing = ArchiveService.List(output);
        Assert.Contains(listing.Entries, e => e.Path == "healthy.txt");
        Assert.DoesNotContain(listing.Entries, e => e.Path == "damaged.txt");
        Assert.True(ArchiveService.Test(output).AllGood);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void Refuses_to_overwrite_an_existing_output()
    {
        var source = MakeZip();
        var output = Path.Combine(_work, "source.repaired.zip");
        File.WriteAllText(output, "keep me");

        Assert.Throws<IOException>(() => ArchiveRepairService.RepairToZip(source, output));
        Assert.Equal("keep me", File.ReadAllText(output));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void Refuses_to_use_the_source_as_the_output()
    {
        var source = MakeZip();
        Assert.Throws<IOException>(() => ArchiveRepairService.RepairToZip(source, source));
    }

    [Fact]
    public void Requires_a_zip_output_extension()
    {
        var source = MakeZip();
        Assert.Throws<ArgumentException>(() => ArchiveRepairService.RepairToZip(source, Path.Combine(_work, "repaired.7z")));
    }
}
