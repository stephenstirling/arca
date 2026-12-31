using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Arca.Core;

namespace Arca;

internal static class Cli
{
    public static int? TryRun(string[] args)
    {
        if (args.Length == 2 && args[0].Equals(PortaSearch.Switch, StringComparison.OrdinalIgnoreCase))
            return SearchInPorta(args[1]);
        if (args.Length > 0 && args[0].Equals("--search-index", StringComparison.OrdinalIgnoreCase))
            return SearchIndex(args);
        if (args.Length > 0 && args[0].Equals("--index-archives", StringComparison.OrdinalIgnoreCase))
            return IndexArchives(args);
        if (args.Any(a => a.Equals("--version", StringComparison.OrdinalIgnoreCase)))
        {
            Print("Arca " + AppBuild.Line);
            return 0;
        }
        if (args.Any(a => a.Equals("--status", StringComparison.OrdinalIgnoreCase)))
        {
            bool running = OtherInstances().Count > 0;
            Print($"Arca {Version}\nStatus: {(running ? "running" : "not running")}");
            return running ? 0 : 1;
        }
        if (args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase)))
            return Quit();
        if (args.Any(a => a.Equals("--unregister", StringComparison.OrdinalIgnoreCase)))
            return Unregister();
        if (args.Any(a => a.Equals("--register", StringComparison.OrdinalIgnoreCase)))
            return Register();
        return null;
    }


    private static int IndexArchives(string[] args)
    {
        if (args.Length < 3 || string.IsNullOrWhiteSpace(args[1]))
        {
            Print(JsonSerializer.Serialize(new { schemaVersion = 1, error = "Usage: Arca.exe --index-archives <catalog.db> <directory> [directory...]" }));
            return 2;
        }

        try
        {
            var result = new ArchiveCatalogService().IndexAsync(args[1], args.Skip(2)).GetAwaiter().GetResult();
            Print(JsonSerializer.Serialize(new { schemaVersion = 1, result }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return result.Errors.Count == 0 && !result.LimitReached ? 0 : 1;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Print(JsonSerializer.Serialize(new { schemaVersion = 1, error = ex.Message }));
            return 2;
        }
    }

    private static int SearchIndex(string[] args)
    {
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
        {
            Print(JsonSerializer.Serialize(new { schemaVersion = 1, error = "Usage: Arca.exe --search-index <archive> [--max-documents <count>]" }));
            return 2;
        }

        int maxDocuments = ArchiveSearchService.DefaultMaxDocuments;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i].Equals("--max-documents", StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length
                && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                maxDocuments = parsed;
                continue;
            }
            Print(JsonSerializer.Serialize(new { schemaVersion = 1, error = $"Invalid search-index option: {args[i]}" }));
            return 2;
        }

        try
        {
            var listing = ArchiveService.List(args[1]);
            Print(ArchiveSearchService.SerializeExport(listing, maxDocuments));
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Print(JsonSerializer.Serialize(new { schemaVersion = 1, error = ex.Message }));
            return 2;
        }
    }

    public static string Version
    {
        get
        {
            var v = FileVersionInfo.GetVersionInfo(Environment.ProcessPath ?? "").ProductVersion ?? "0";
            var plus = v.IndexOf('+');
            return plus >= 0 ? v[..plus] : v;
        }
    }

    private static List<Process> OtherInstances()
    {
        var self = Environment.ProcessId;
        var others = new List<Process>();
        foreach (var p in Process.GetProcessesByName("Arca"))
        {
            if (p.Id == self) p.Dispose();
            else others.Add(p);
        }
        return others;
    }

    private static int Quit()
    {
        var others = OtherInstances();
        if (others.Count == 0)
        {
            Print("Arca is not running.");
            return 0;
        }
        try
        {
            CloseWindows(others.Select(p => (uint)p.Id).ToHashSet());
            for (int i = 0; i < 100; i++)
            {
                Thread.Sleep(100);
                if (others.All(HasExited))
                {
                    Print("Arca closed.");
                    return 0;
                }
            }
            Print("Arca did not close within 10 seconds.");
            return 1;
        }
        finally
        {
            foreach (var p in others) p.Dispose();
        }
    }

    /// <summary>Asks every window of these processes to close, as its X button does: an image preview is a window of its own.</summary>
    private static void CloseWindows(HashSet<uint> processes)
    {
        const uint wmClose = 0x0010;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (processes.Contains(owner) && IsWindowVisible(window) && GetWindow(window, 4 /* its owner window */) == IntPtr.Zero)
                PostMessageW(window, wmClose, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint which);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    /// <summary>File Explorer's classic menu, "Search this name in Porta": opens the same link as the modern menu.</summary>
    private static int SearchInPorta(string path)
    {
        var uri = PortaSearch.UriFor(PortaSearch.TermFor(path, Directory.Exists(path)));
        if (uri is null) return 2;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            return 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return 1;   // Porta was uninstalled since Arca last started; the entry goes at the next start.
        }
    }

    /// <summary>Integra runs this after installing, updating or going back a version, so Windows follows without Arca being started.</summary>
    private static int Register()
    {
        if (AppBuild.IsTestBuild)
        {
            Print("This is a test build, which is never registered. Nothing was changed.");
            return 0;
        }
        bool done = Associations.Register();
        Print(done ? "Arca is registered for Open with, Default apps and File Explorer."
                   : "Nothing was registered: Integra lists another copy of Arca as the installed one, or Windows refused the change.");
        return done ? 0 : 1;
    }

    private static int Unregister()
    {
        try
        {
            Associations.Unregister();
            Print(AppBuild.IsTestBuild ? "This is a test build, which is never registered. Nothing was changed." : "Arca removed from Open with and Default apps.");
            return 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            Print("Could not change the registry: " + ex.Message);
            return 1;
        }
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int processId);
    private const int StdOutput = -11;
    private const int AttachParentProcess = -1;

    private static void Print(string text)
    {
        try
        {
            var handle = GetStdHandle(StdOutput);
            Stream stream;
            if (handle != IntPtr.Zero && handle != new IntPtr(-1) && GetFileType(handle) != 0)
                stream = Console.OpenStandardOutput();
            else if (AttachConsole(AttachParentProcess))
                stream = new FileStream("CONOUT$", FileMode.Open, FileAccess.Write);
            else
                return;
            using (stream)
            {
                var bytes = new UTF8Encoding(false).GetBytes(text + "\r\n");
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
