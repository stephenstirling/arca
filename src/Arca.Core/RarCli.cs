using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Arca.Core;

/// <summary>
/// Creates RAR5 archives by invoking the user's separately installed RARLAB command-line archiver.
/// Arca does not contain or redistribute the proprietary RAR compression implementation.
/// </summary>
internal static class RarCli
{
    private static readonly Regex Percent = new(@"(?<percent>\d{1,3})%", RegexOptions.CultureInvariant);

    public static string FindExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinRAR", "rar.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinRAR", "rar.exe"),
        };
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var candidate = Path.Combine(folder, "rar.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }

        throw new FileNotFoundException(
            "RAR creation requires RARLAB's rar.exe. Install WinRAR, or add its folder to PATH. Arca does not bundle the proprietary RAR compressor.");
    }

    internal static List<string> Arguments(string archive, CreateOptions options, string listFile)
    {
        var args = new List<string>
        {
            "a",
            "-ma5",
            "-m" + (options.Level switch
            {
                PackLevel.Store => "0",
                PackLevel.Fast => "1",
                PackLevel.Normal => "3",
                PackLevel.Maximum => "5",
                _ => "3",
            }),
            "-scul",
            "-y",
        };
        if (options.RarSolid) args.Add("-s");
        if (options.RarRecoveryRecordPercent > 0) args.Add("-rr" + options.RarRecoveryRecordPercent.ToString(System.Globalization.CultureInfo.InvariantCulture));
        args.Add(archive);
        args.Add("@" + listFile);
        return args;
    }

    public static string Create(
        string exe,
        string target,
        CreateOptions options,
        IReadOnlyList<(string File, string EntryName)> plan,
        CreateResult result,
        IProgress<ExtractProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(exe))
            throw new FileNotFoundException("RAR creation requires RARLAB's rar.exe. Install WinRAR or set the RAR executable path.", exe);
        if (plan.Count == 0) throw new IOException("There are no files to add.");

        var folder = Path.GetDirectoryName(target)!;
        var staging = Path.Combine(folder, ".arca-rar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var stagedArchive = Path.Combine(staging, "archive.rar");
        long totalBytes = plan.Sum(p => SafeLength(p.File));

        try
        {
            foreach (var group in SevenZipCli.GroupByRoot(plan))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var listFile = Path.Combine(staging, "list-" + Guid.NewGuid().ToString("N") + ".txt");
                try
                {
                    // RAR's -scul switch reads UTF-16 little-endian list files, preserving non-ASCII paths.
                    File.WriteAllText(listFile, string.Join(Environment.NewLine, group.Relative), new UnicodeEncoding(false, true));
                    Run(exe, group.Root, Arguments(stagedArchive, options, listFile), totalBytes, result, progress, cancellationToken);
                }
                finally
                {
                    try { File.Delete(listFile); } catch (IOException) { }
                }
            }

            if (!File.Exists(stagedArchive))
                throw new IOException("RAR did not produce an archive.");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(stagedArchive, target, overwrite: options.Overwrite);

            foreach (var (file, _) in plan)
            {
                result.FilesAdded++;
                result.BytesAdded += SafeLength(file);
            }
            return target;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void Run(
        string exe, string workingDirectory, List<string> args, long totalBytes,
        CreateResult result, IProgress<ExtractProgress>? progress, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("RAR did not start.");
        using var kill = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });

        var error = process.StandardError.ReadToEndAsync();
        string? line;
        while ((line = process.StandardOutput.ReadLine()) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (Match match in Percent.Matches(line))
            {
                var percent = Math.Clamp(int.Parse(match.Groups["percent"].Value, System.Globalization.CultureInfo.InvariantCulture), 0, 100);
                progress?.Report(new ExtractProgress("", result.FilesAdded, totalBytes * percent / 100, totalBytes));
            }
        }
        process.WaitForExit();
        var errorText = error.GetAwaiter().GetResult();
        cancellationToken.ThrowIfCancellationRequested();

        // RAR returns 1 for a warning, including files it could not read. Do not silently report a complete archive.
        if (process.ExitCode != 0)
            throw new IOException("RAR could not create the archive" +
                (errorText.Length > 0 ? ": " + errorText.Trim() : $" (exit code {process.ExitCode})."));
    }

    private static long SafeLength(string file)
    {
        try { return new FileInfo(file).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}
