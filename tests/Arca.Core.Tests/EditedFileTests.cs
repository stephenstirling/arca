using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class EditedFileTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-edit-" + Guid.NewGuid().ToString("N"));

    public EditedFileTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_work, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void AChangeInContentIsNoticed_ATouchIsNot()
    {
        var path = Write("notes.txt", "first");
        var edited = EditedFile.Start(@"C:\a.zip", "docs/notes.txt", path);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        Assert.False(edited.HasChanged());

        File.WriteAllText(path, "second");
        Assert.True(edited.HasChanged());

        File.WriteAllText(path, "first");
        Assert.False(edited.HasChanged()); // saved back to what the archive has
    }

    [Fact]
    public void AfterSavingOnlyLaterChangesCount()
    {
        var path = Write("notes.txt", "first");
        var edited = EditedFile.Start(@"C:\a.zip", "notes.txt", path);
        File.WriteAllText(path, "second");
        var snapshot = edited.Snapshot(Path.Combine(_work, "save"))!;
        File.WriteAllText(path, "third"); // saved again in its app while Arca was writing the archive
        edited.MarkSaved(snapshot);

        Assert.Equal("second", File.ReadAllText(snapshot));
        Assert.Equal("notes.txt", Path.GetFileName(snapshot));
        Assert.True(edited.HasChanged());
        File.WriteAllText(path, "second");
        Assert.False(edited.HasChanged());
    }

    [Fact]
    public void DismissingKeepsTheContentAsIs()
    {
        var path = Write("notes.txt", "first");
        var edited = EditedFile.Start(@"C:\a.zip", "notes.txt", path);
        File.WriteAllText(path, "second");
        edited.Dismiss();
        Assert.False(edited.HasChanged());
    }

    [Fact]
    public void AFileThatIsGoneOrBusyIsNotReportedAsChanged()
    {
        var path = Write("notes.txt", "first");
        var edited = EditedFile.Start(@"C:\a.zip", "notes.txt", path);
        File.Delete(path);
        Assert.False(edited.HasChanged());
    }

    [Fact]
    public void KnowsWhichArchiveFolderTheEntryIsIn()
    {
        var path = Write("notes.txt", "x");
        Assert.Equal("docs/2026", EditedFile.Start(@"C:\a.zip", "docs/2026/notes.txt", path).FolderInArchive);
        Assert.Equal("", EditedFile.Start(@"C:\a.zip", "notes.txt", path).FolderInArchive);
        Assert.Equal("notes.txt", EditedFile.Start(@"C:\a.zip", "notes.txt", path).Name);
    }
}
