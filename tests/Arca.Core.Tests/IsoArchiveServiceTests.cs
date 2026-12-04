using System.Text;
using Arca.Core;
using DiscUtils.Iso9660;
using Xunit;

namespace Arca.Core.Tests;

public sealed class IsoArchiveServiceTests
{
    [Fact]
    public void Lists_tests_and_extracts_a_joliet_image()
    {
        var temp = Path.Combine(Path.GetTempPath(), "arca-iso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var image = Path.Combine(temp, "sample.iso");
            var builder = new CDBuilder { UseJoliet = true, VolumeIdentifier = "ARCA_TEST" };
            builder.AddFile(@"資料\hello.txt", Encoding.UTF8.GetBytes("hello from ISO"));
            builder.Build(image);

            Assert.True(ArchiveService.CanOpen(image));
            var listing = ArchiveService.List(image);
            Assert.Equal(ArchiveFormat.Iso, listing.Format);
            Assert.Contains(listing.Entries, e => !e.IsDirectory && e.Path.EndsWith("hello.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(listing.Warnings, w => w.Kind == "no-checksums");

            var tested = ArchiveService.Test(image);
            Assert.True(tested.AllGood);
            Assert.Equal(1, tested.FilesOk);

            var destination = Path.Combine(temp, "out");
            var extracted = ArchiveService.Extract(image, destination,
                new ExtractOptions { SmartFolder = false, PropagateMarkOfTheWeb = false });
            Assert.True(extracted.Completed);
            Assert.Equal(1, extracted.FilesExtracted);
            Assert.Equal("hello from ISO", File.ReadAllText(Path.Combine(destination, "資料", "hello.txt")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void Extraction_obeys_the_output_size_limit()
    {
        var temp = Path.Combine(Path.GetTempPath(), "arca-iso-limit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var image = Path.Combine(temp, "sample.iso");
            var builder = new CDBuilder { UseJoliet = true };
            builder.AddFile("large.bin", new byte[1024]);
            builder.Build(image);

            var result = ArchiveService.Extract(image, Path.Combine(temp, "out"),
                new ExtractOptions
                {
                    SmartFolder = false,
                    PropagateMarkOfTheWeb = false,
                    Limits = new SafetyLimits { MaxTotalBytes = 128, MinBytesForRatioCheck = long.MaxValue }
                });

            Assert.False(result.Completed);
            Assert.NotNull(result.AbortReason);
            Assert.False(File.Exists(Path.Combine(temp, "out", "large.bin")));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }
}
