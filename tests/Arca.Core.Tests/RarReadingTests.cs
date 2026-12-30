using System.Diagnostics;
using System.Text;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>Reading RAR files: ordinary and solid ones, damaged ones, and one made to hang the program that opens it.</summary>
public sealed class RarReadingTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-rar-" + Guid.NewGuid().ToString("N"));

    public RarReadingTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string Save(string name, byte[] bytes)
    {
        var path = Path.Combine(_work, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Block(byte type, ushort flags, byte[] fields)
    {
        var body = new List<byte> { type };
        body.AddRange(BitConverter.GetBytes(flags));
        body.AddRange(BitConverter.GetBytes((ushort)(7 + fields.Length)));
        body.AddRange(fields);
        var crc = (ushort)Crc32.Finish(Crc32.Update(Crc32.Seed, body.ToArray()));
        return [.. BitConverter.GetBytes(crc), .. body];
    }

    /// <summary>A RAR4 with its files stored uncompressed.</summary>
    private static byte[] MakeRar(bool solid, params (string Name, string Content)[] files)
    {
        var rar = new List<byte>("Rar!\x1a\x07\0"u8.ToArray());
        rar.AddRange(Block(0x73, (ushort)(solid ? 8 : 0), new byte[6]));
        bool first = true;
        foreach (var (name, content) in files)
        {
            var data = Encoding.ASCII.GetBytes(content);
            var fields = new List<byte>();
            fields.AddRange(BitConverter.GetBytes(data.Length));
            fields.AddRange(BitConverter.GetBytes(data.Length));
            fields.Add(2);   // made on Windows
            fields.AddRange(BitConverter.GetBytes(Crc32.Finish(Crc32.Update(Crc32.Seed, data))));
            fields.AddRange(BitConverter.GetBytes(0x5A8E3100));
            fields.Add(29);
            fields.Add(0x30);   // stored
            fields.AddRange(BitConverter.GetBytes((ushort)name.Length));
            fields.AddRange(BitConverter.GetBytes(0x20));
            fields.AddRange(Encoding.ASCII.GetBytes(name));
            rar.AddRange(Block(0x74, (ushort)(0x8000 | (solid && !first ? 0x10 : 0)), fields.ToArray()));
            rar.AddRange(data);
            first = false;
        }
        rar.AddRange(Block(0x7B, 0x4000, []));
        return rar.ToArray();
    }

    /// <summary>The 89-byte RAR from GHSA-9wqh-c734-p5x8: its one file holds a program that jumps to itself for ever.</summary>
    private static byte[] EndlessRar(bool solid)
    {
        var bytes = Convert.FromHexString("526172211a0700cf907300000d00000000000000185f74008025001900000008000000021819614b00318e5a1d33050020000000612e74787408c0800000000000000cb08dfeccb7ff7d2000101202051060c43d7b00400700");
        if (solid) Block(0x73, 8, new byte[6]).CopyTo(bytes, 7);
        return bytes;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Opens_tests_and_extracts_a_rar(bool solid)
    {
        var rar = Save("a.rar", MakeRar(solid, ("one.txt", "first file"), ("two.txt", "second file"), ("..\\out.txt", "escape")));

        var listing = ArchiveService.List(rar);
        Assert.Equal(solid, listing.IsSolid);
        Assert.Equal(3, listing.FileCount);
        Assert.True(ArchiveService.Test(rar).AllGood);

        var result = ArchiveService.Extract(rar, Path.Combine(_work, "out"), new ExtractOptions { SmartFolder = false });
        Assert.Equal(2, result.FilesExtracted);
        Assert.Single(result.Skipped);
        Assert.Equal("second file", File.ReadAllText(Path.Combine(_work, "out", "two.txt")));
        Assert.False(File.Exists(Path.Combine(_work, "out.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Extracts_only_the_chosen_file(bool solid)
    {
        var rar = Save("a.rar", MakeRar(solid, ("one.txt", "first file"), ("two.txt", "second file")));
        var result = ArchiveService.Extract(rar, Path.Combine(_work, "out"), new ExtractOptions { Only = ["two.txt"] });
        Assert.Equal(1, result.FilesExtracted);
        Assert.Equal("second file", File.ReadAllText(Path.Combine(_work, "out", "two.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_damaged_file_in_a_rar_is_reported_and_not_kept(bool solid)
    {
        var bytes = MakeRar(solid, ("one.txt", "first file"), ("two.txt", "second file"));
        bytes[Encoding.ASCII.GetString(bytes).IndexOf("second file", StringComparison.Ordinal)] ^= 1;
        var rar = Save("bad.rar", bytes);

        var result = ArchiveService.Extract(rar, Path.Combine(_work, "out"), new ExtractOptions { SmartFolder = false });
        Assert.Equal(1, result.FilesExtracted);
        Assert.Equal("two.txt", Assert.Single(result.Skipped).Path);
        Assert.False(File.Exists(Path.Combine(_work, "out", "two.txt")));
        Assert.False(ArchiveService.Test(rar).AllGood);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rar_that_never_finishes_cannot_hang_arca(bool solid)
    {
        var rar = Save("endless.rar", EndlessRar(solid));
        var limits = new SafetyLimits { MaxStall = TimeSpan.FromSeconds(1) };
        var clock = Stopwatch.StartNew();

        // Opening unpacks nothing, so it can't hang. Run apart, so that a hang fails the test instead of stopping them all.
        Assert.Equal(1, (await Task.Run(() => ArchiveService.List(rar)).WaitAsync(TimeSpan.FromSeconds(20))).FileCount);

        var extracted = await Task.Run(() => ArchiveService.Extract(rar, Path.Combine(_work, "out"), new ExtractOptions { Limits = limits })).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, extracted.FilesExtracted);
        Assert.True(extracted.AbortReason is not null || extracted.Skipped.Count == 1);
        Assert.Empty(Directory.GetFiles(Path.Combine(_work, "out")));

        var tested = await Task.Run(() => ArchiveService.Test(rar, limits: limits)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(tested.AbortReason is not null || !tested.AllGood);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData(100_005, 11)]
    [InlineData(5, 11)]
    [InlineData(81920, 15)]
    public void Padding_after_a_files_real_end_is_left_out(int size, int padding)
    {
        using var guard = new StallGuard(TimeSpan.FromSeconds(20), default);
        using var result = new MemoryStream();
        using (var data = guard.Wrap(() => new MemoryStream(new byte[size + padding]), size)) data.CopyTo(result);
        Assert.Equal(size, result.Length);

        using var tooLong = guard.Wrap(() => new MemoryStream(new byte[size + 16]), size);
        Assert.Throws<InvalidDataException>(() => tooLong.CopyTo(Stream.Null));
    }

    [Fact]
    public void Cancel_works_in_the_middle_of_a_step_that_never_ends()
    {
        using var never = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource(200);
        using var guard = new StallGuard(TimeSpan.FromMinutes(5), cancel.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => guard.Run(() => { never.Wait(TimeSpan.FromSeconds(20)); return 0; }));
        Assert.True(guard.Abandoned);
        Assert.Throws<StalledArchiveException>(() => guard.Run(() => 0));
        never.Set();
    }
}
