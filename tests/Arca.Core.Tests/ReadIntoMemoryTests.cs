using System.IO.Compression;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>Pictures from password-protected archives are read into memory and never written to disk.</summary>
public sealed class ReadIntoMemoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("arca-memory-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Protected(CreateFormat format, byte[] content)
    {
        var pictures = Directory.CreateDirectory(Path.Combine(_dir, "pictures")).FullName;
        File.WriteAllBytes(Path.Combine(pictures, "one.bin"), content);
        File.WriteAllBytes(Path.Combine(pictures, "two.bin"), [1, 2, 3]);
        var archive = Path.Combine(_dir, "locked" + ArchiveWriter.Extension(format));
        ArchiveWriter.Create(archive, [pictures], new CreateOptions { Format = format, Password = "secret" });
        Directory.Delete(pictures, recursive: true);
        return archive;
    }

    [Theory]
    [InlineData(CreateFormat.Zip)]
    [InlineData(CreateFormat.SevenZip)]
    public void Reads_only_what_was_asked_for_and_leaves_nothing_on_disk(CreateFormat format)
    {
        if (!OperatingSystem.IsWindows()) return;
        var content = new byte[300_000];
        new Random(1).NextBytes(content);
        var archive = Protected(format, content);

        var result = ArchiveService.ReadIntoMemory(archive, ["pictures/one.bin"], "secret", SafetyLimits.Default);

        Assert.Equal(content, Assert.Single(result.Files).Value);
        Assert.Null(result.AbortReason);
        Assert.Equal([archive], Directory.GetFileSystemEntries(_dir));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    public void Without_the_right_password_there_is_no_content(string? password)
    {
        if (!OperatingSystem.IsWindows()) return;
        var archive = Protected(CreateFormat.Zip, new byte[1000]);
        MemoryResult? result = null;
        try { result = ArchiveService.ReadIntoMemory(archive, ["pictures/one.bin"], password, SafetyLimits.Default); }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { }
        Assert.Empty(result?.Files ?? []);
    }

    private string Zip(params (string Name, int Length)[] files)
    {
        var path = Path.Combine(_dir, "plain.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, length) in files)
        {
            using var to = zip.CreateEntry(name).Open();
            to.Write(new byte[length]);
        }
        return path;
    }

    [Fact]
    public void Stops_at_the_size_limit()
    {
        var archive = Zip(("small.bin", 10), ("big.bin", 5_000_000));
        var result = ArchiveService.ReadIntoMemory(archive, ["small.bin", "big.bin"], null, new SafetyLimits { MaxTotalBytes = 1_000_000 });
        Assert.Equal(["small.bin"], result.Files.Keys);
        Assert.NotNull(result.AbortReason);
    }

    [Fact]
    public void Refuses_unsafe_names()
    {
        var archive = Zip(("../outside.bin", 10));
        var result = ArchiveService.ReadIntoMemory(archive, ["../outside.bin"], null, SafetyLimits.Default);
        Assert.Empty(result.Files);
        Assert.Single(result.Skipped);
    }
}
