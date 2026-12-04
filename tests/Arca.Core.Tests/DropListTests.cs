using System.Text;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public sealed class DropListTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "arca-drop-" + Guid.NewGuid().ToString("N"));

    public DropListTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch (IOException) { }
    }

    private string Touch(string name)
    {
        var path = Path.Combine(_work, name);
        File.WriteAllText(path, "x");
        return path;
    }

    /// <summary>A list exactly as the drop handler writes it: UTF-16 with a byte order mark, CRLF lines.</summary>
    private string WriteList(params string[] paths)
    {
        var list = Path.Combine(_work, "drop.txt");
        File.WriteAllText(list, string.Concat(paths.Select(p => p + "\r\n")), new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        return list;
    }

    [Fact]
    public void ReadsTheHandlersFormat_IncludingNamesOutsideAscii()
    {
        var file = Touch("Résumé – 2026.pdf");
        var folder = Directory.CreateDirectory(Path.Combine(_work, "写真")).FullName;
        var list = WriteList(file, folder);

        var paths = DropList.Read(list, Path.Combine(_work, "target.zip"));

        Assert.Equal([file, folder], paths);
    }

    [Fact]
    public void LeavesOutTheArchiveItself_MissingPathsAndDuplicates()
    {
        var archive = Touch("target.zip");
        var kept = Touch("notes.txt");
        var list = WriteList(archive, kept, Path.Combine(_work, "gone.txt"), kept, "");

        Assert.Equal([kept], DropList.Read(list, archive));
    }

    [Fact]
    public void DeletesTheListOnceRead()
    {
        var list = WriteList(Touch("a.txt"));
        DropList.Read(list, Path.Combine(_work, "target.zip"));
        Assert.False(File.Exists(list));
    }
}
