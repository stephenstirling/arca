using System.Text;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class CabArchiveServiceTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-cab-" + Guid.NewGuid().ToString("N"));
    private static void RequireSevenZip()
    {
        if (OperatingSystem.IsWindows())
            Assert.True(File.Exists(SevenZipCli.DefaultPath), "The bundled 7-Zip executable must be copied beside the test assembly.");
    }

    public CabArchiveServiceTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Lists_tests_and_extracts_a_stored_cabinet()
    {
        if (!OperatingSystem.IsWindows()) return;
        RequireSevenZip();

        var cab = MakeCab("hello.txt", Encoding.UTF8.GetBytes("hello from CAB"));
        Assert.True(ArchiveService.CanOpen(cab));

        var listing = ArchiveService.List(cab);
        Assert.Equal(ArchiveFormat.Cab, listing.Format);
        var entry = Assert.Single(listing.Entries.Where(e => !e.IsDirectory));
        Assert.Equal("hello.txt", entry.Path);
        Assert.Equal(14, entry.Size);

        var tested = ArchiveService.Test(cab);
        Assert.True(tested.AllGood);
        Assert.Equal(1, tested.FilesOk);

        var destination = Path.Combine(_work, "out");
        var extracted = ArchiveService.Extract(cab, destination, new ExtractOptions
        {
            SmartFolder = false,
            PropagateMarkOfTheWeb = false,
        });
        Assert.True(extracted.Completed);
        Assert.Equal(1, extracted.FilesExtracted);
        Assert.Equal("hello from CAB", File.ReadAllText(Path.Combine(destination, "hello.txt")));
    }

    [Fact]
    public void Rejects_path_traversal_in_cabinet_entries()
    {
        if (!OperatingSystem.IsWindows()) return;
        RequireSevenZip();

        var cab = MakeCab("../escaped.txt", Encoding.UTF8.GetBytes("must not escape"));
        var destination = Path.Combine(_work, "safe");
        var result = ArchiveService.Extract(cab, destination, new ExtractOptions
        {
            SmartFolder = false,
            PropagateMarkOfTheWeb = false,
        });

        if (Directory.Exists(destination))
            Assert.Empty(Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories));
        Assert.Contains(result.Skipped, e => e.Path.Contains("escaped.txt", StringComparison.OrdinalIgnoreCase));
        Assert.False(File.Exists(Path.Combine(_work, "escaped.txt")));
    }

    [Fact]
    public void Enforces_output_size_limits_without_committing_a_partial_file()
    {
        if (!OperatingSystem.IsWindows()) return;
        RequireSevenZip();

        var cab = MakeCab("large.bin", new byte[1024]);
        var destination = Path.Combine(_work, "limited");
        var result = ArchiveService.Extract(cab, destination, new ExtractOptions
        {
            SmartFolder = false,
            PropagateMarkOfTheWeb = false,
            Limits = new SafetyLimits { MaxTotalBytes = 128, MinBytesForRatioCheck = long.MaxValue },
        });

        Assert.False(result.Completed);
        Assert.NotNull(result.AbortReason);
        Assert.False(File.Exists(Path.Combine(destination, "large.bin")));
    }

    private string MakeCab(string entryName, byte[] content)
    {
        if (content.Length > 32_768) throw new ArgumentOutOfRangeException(nameof(content));
        var name = Encoding.ASCII.GetBytes(entryName + "\0");
        const int headerSize = 36;
        const int folderSize = 8;
        const int fileHeaderSize = 16;
        int filesOffset = headerSize + folderSize;
        int dataOffset = filesOffset + fileHeaderSize + name.Length;
        int cabinetSize = dataOffset + 8 + content.Length;

        var path = Path.Combine(_work, Guid.NewGuid().ToString("N") + ".cab");
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false);

        writer.Write(Encoding.ASCII.GetBytes("MSCF"));
        writer.Write(0u);                    // reserved1
        writer.Write((uint)cabinetSize);    // cbCabinet
        writer.Write(0u);                    // reserved2
        writer.Write((uint)filesOffset);    // coffFiles
        writer.Write(0u);                    // reserved3
        writer.Write((byte)3);              // minor version
        writer.Write((byte)1);              // major version
        writer.Write((ushort)1);            // folders
        writer.Write((ushort)1);            // files
        writer.Write((ushort)0);            // flags
        writer.Write((ushort)0x1234);       // set ID
        writer.Write((ushort)0);            // cabinet index

        writer.Write((uint)dataOffset);     // CFFOLDER coffCabStart
        writer.Write((ushort)1);            // CFFOLDER cCFData
        writer.Write((ushort)0);            // stored compression

        writer.Write((uint)content.Length); // CFFILE cbFile
        writer.Write(0u);                    // CFFILE uoffFolderStart
        writer.Write((ushort)0);            // CFFILE iFolder
        writer.Write((ushort)0);            // DOS date
        writer.Write((ushort)0);            // DOS time
        writer.Write((ushort)0x20);         // archive attribute
        writer.Write(name);

        writer.Write(0u);                    // CFDATA checksum omitted
        writer.Write((ushort)content.Length);
        writer.Write((ushort)content.Length);
        writer.Write(content);
        return path;
    }
}
