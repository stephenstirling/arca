namespace Arca.Core;

/// <summary>Writes a completed archive as consecutive byte-for-byte volumes.</summary>
internal static class ArchiveVolumeWriter
{
    public static string Split(string sourcePath, string archivePath, long volumeSizeBytes, CancellationToken cancellationToken)
    {
        if (volumeSizeBytes < 1) throw new ArgumentOutOfRangeException(nameof(volumeSizeBytes));
        var directory = Path.GetDirectoryName(Path.GetFullPath(archivePath))!;
        var fileName = Path.GetFileName(archivePath);
        var staging = Path.Combine(directory, ".arca-volumes-" + Guid.NewGuid().ToString("N"));
        var staged = new List<string>();
        var committed = new List<string>();
        Directory.CreateDirectory(staging);
        try
        {
            using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var buffer = new byte[128 * 1024];
                long remaining = 0;
                FileStream? output = null;
                try
                {
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var offset = 0;
                        while (offset < read)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (output is null || remaining == 0)
                            {
                                output?.Dispose();
                                var part = staged.Count + 1;
                                var path = Path.Combine(staging, fileName + "." + part.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
                                output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                                staged.Add(path);
                                remaining = volumeSizeBytes;
                            }
                            var count = (int)Math.Min(read - offset, remaining);
                            output.Write(buffer, offset, count);
                            offset += count;
                            remaining -= count;
                        }
                    }
                }
                finally
                {
                    output?.Dispose();
                }
            }

            if (staged.Count == 0)
                throw new IOException("The archive is empty and cannot be split into volumes.");

            // If the archive fits in one volume, keep the ordinary .7z filename rather than creating a misleading .001.
            var destinations = staged.Count == 1
                ? new List<string> { archivePath }
                : staged.Select((_, i) => archivePath + "." + (i + 1).ToString("D3", System.Globalization.CultureInfo.InvariantCulture)).ToList();
            var collision = File.Exists(archivePath) || Directory.Exists(archivePath)
                ? archivePath
                : destinations.FirstOrDefault(p => File.Exists(p) || Directory.Exists(p));
            if (collision is not null)
                throw new IOException($"Cannot create split archive because {Path.GetFileName(collision)} already exists.");

            for (var i = 0; i < staged.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staged[i], destinations[i]);
                committed.Add(destinations[i]);
            }
            return destinations[0];
        }
        catch
        {
            foreach (var path in committed)
            {
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            throw;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
