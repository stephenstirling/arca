using System.IO.Compression;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class ArchiveCatalogServiceTests
{
    [Fact]
    public async Task IndexesArchivesThenSkipsUnchangedAndSearchesEntries()
    {
        var root = CreateTempDirectory();
        try
        {
            var archive = Path.Combine(root, "photos.zip");
            var catalog = Path.Combine(root, "catalog.db");
            CreateZip(archive, ("summer/portrait.jpg", "image"), ("notes.txt", "notes"));
            var service = new ArchiveCatalogService();

            var first = await service.IndexAsync(catalog, [root]);
            Assert.Equal(1, first.ArchivesIndexed);
            Assert.Equal(2, first.DocumentsIndexed);

            var matches = await service.SearchAsync(catalog, "portrait", ".jpg");
            var match = Assert.Single(matches);
            Assert.Equal("summer/portrait.jpg", match.EntryPath);
            Assert.Equal("photos.zip", match.ArchiveName);

            var second = await service.IndexAsync(catalog, [root]);
            Assert.Equal(0, second.ArchivesIndexed);
            Assert.Equal(1, second.ArchivesSkipped);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ReindexesChangedArchiveAndRemovesDeletedArchive()
    {
        var root = CreateTempDirectory();
        try
        {
            var archive = Path.Combine(root, "items.zip");
            var catalog = Path.Combine(root, "catalog.db");
            var service = new ArchiveCatalogService();
            CreateZip(archive, ("old.txt", "old"));
            await service.IndexAsync(catalog, [root]);

            File.Delete(archive);
            CreateZip(archive, ("new.txt", "new content with a different size"));
            File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddSeconds(2));
            var changed = await service.IndexAsync(catalog, [root]);
            Assert.Equal(1, changed.ArchivesIndexed);
            Assert.Contains(await service.SearchAsync(catalog, "new"), x => x.Name == "new.txt");
            Assert.Empty(await service.SearchAsync(catalog, "old"));

            File.Delete(archive);
            var removed = await service.IndexAsync(catalog, [root]);
            Assert.Equal(1, removed.ArchivesRemoved);
            Assert.Empty(await service.SearchAsync(catalog));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ContinuesAfterUnreadableArchiveAndHonorsCancellation()
    {
        var root = CreateTempDirectory();
        try
        {
            var catalog = Path.Combine(root, "catalog.db");
            CreateZip(Path.Combine(root, "good.zip"), ("ok.txt", "ok"));
            File.WriteAllBytes(Path.Combine(root, "broken.zip"), [0x50, 0x4B, 0x03, 0x04, 1, 2, 3]);
            var service = new ArchiveCatalogService();

            var result = await service.IndexAsync(catalog, [root]);
            Assert.Equal(1, result.ArchivesIndexed);
            Assert.NotEmpty(result.Errors);

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.IndexAsync(catalog, [root], cancellationToken: cancellation.Token));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void CreateZip(string path, params (string Name, string Content)[] entries)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(content);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "arca-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
