using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FishZeta.Interop;
using FishZeta.Resources;

namespace FishZeta.Services;

public enum QuickPreviewKind
{
    Image,
    TextCode,
    Pdf,
    Directory,
    Unsupported
}

public sealed record QuickPreviewMetadata(
    string FullPath,
    string DisplayName,
    QuickPreviewKind Kind,
    long? SizeBytes,
    DateTime? LastWriteTimeUtc,
    string? Extension,
    int? DirectoryItemCount);

public sealed record QuickPreviewPayload(
    QuickPreviewMetadata Metadata,
    ImageSource? Image,
    string? TextContent,
    bool TextTruncated,
    string? ErrorMessage);

public static class QuickPreviewService
{
    public const int MaxPreviewTextBytes = 128 * 1024;
    public const int MaxImageDecodeWidth = 960;
    public const int MaxDirectoryEntries = 50;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico", ".tif", ".tiff"
    };

    private static readonly HashSet<string> TextCodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".json", ".jsonc", ".xml", ".xaml", ".csproj", ".sln", ".slnx",
        ".props", ".targets", ".config", ".ini", ".cfg", ".conf", ".yaml", ".yml", ".toml", ".csv",
        ".tsv", ".log", ".env", ".gitignore", ".editorconfig", ".ps1", ".psm1", ".bat", ".cmd", ".sh",
        ".cs", ".fs", ".vb", ".c", ".h", ".cpp", ".hpp", ".cc", ".rs", ".go", ".java", ".kt", ".kts",
        ".py", ".js", ".jsx", ".ts", ".tsx", ".mjs", ".cjs", ".css", ".scss", ".less", ".html", ".htm",
        ".svg", ".sql", ".lua", ".rb", ".php", ".swift", ".dart", ".r", ".reg"
    };

    public static QuickPreviewKind ClassifyPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return QuickPreviewKind.Unsupported;

        if (Directory.Exists(path))
            return QuickPreviewKind.Directory;

        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
        {
            var fileName = Path.GetFileName(path);
            if (fileName.Equals("README", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("LICENSE", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("Makefile", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase))
            {
                return QuickPreviewKind.TextCode;
            }
            return QuickPreviewKind.Unsupported;
        }

        if (ImageExtensions.Contains(ext))
            return QuickPreviewKind.Image;

        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return QuickPreviewKind.Pdf;

        if (TextCodeExtensions.Contains(ext))
            return QuickPreviewKind.TextCode;

        return QuickPreviewKind.Unsupported;
    }

    /// <summary>
    /// Attempts to trigger an already-running QuickLook instance via its standard per-user named pipe.
    /// Returns true if QuickLook accepted the toggle message; false if QuickLook is not running.
    /// </summary>
    public static bool TryToggleQuickLook(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        try
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(sid))
                return false;

            var pipeName = $"QuickLook.App.Pipe.{sid}";
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(timeout: 120);

            var payload = Encoding.UTF8.GetBytes($"QuickLook.App.PipeMessages.Toggle|{fullPath}\r\n");
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<QuickPreviewPayload> LoadPreviewAsync(
        string fullPath,
        IShellIconService? iconService,
        CancellationToken cancellationToken = default)
    {
        var displayName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = fullPath;

        var isDir = await Task.Run(() => Directory.Exists(fullPath), cancellationToken);
        var isFile = !isDir && await Task.Run(() => File.Exists(fullPath), cancellationToken);

        if (!isDir && !isFile)
        {
            var missingMeta = new QuickPreviewMetadata(
                fullPath,
                displayName,
                QuickPreviewKind.Unsupported,
                null,
                null,
                Path.GetExtension(fullPath),
                null);
            return new QuickPreviewPayload(missingMeta, null, null, false, Strings.QuickPreview_FileNotFound);
        }

        var kind = isDir ? QuickPreviewKind.Directory : ClassifyPath(fullPath);

        if (kind == QuickPreviewKind.Directory)
        {
            return await LoadDirectoryPreviewAsync(fullPath, displayName, iconService, cancellationToken);
        }

        var (sizeBytes, lastWriteUtc, ext) = await Task.Run(() =>
        {
            try
            {
                var info = new FileInfo(fullPath);
                return ((long?)info.Length, (DateTime?)info.LastWriteTimeUtc, info.Extension);
            }
            catch
            {
                return ((long?)null, (DateTime?)null, Path.GetExtension(fullPath));
            }
        }, cancellationToken);

        var meta = new QuickPreviewMetadata(fullPath, displayName, kind, sizeBytes, lastWriteUtc, ext, null);

        if (kind == QuickPreviewKind.Image)
        {
            var img = await Task.Run(() => TryDecodeImage(fullPath), cancellationToken);
            if (img is not null)
                return new QuickPreviewPayload(meta, img, null, false, null);
            // Fall through to shell thumbnail if WPF decoder cannot decode (e.g. unsupported WebP codec)
        }
        else if (kind == QuickPreviewKind.TextCode)
        {
            var (text, truncated, isBinary) = await Task.Run(() => ReadBoundedText(fullPath), cancellationToken);
            if (!isBinary && text is not null)
                return new QuickPreviewPayload(meta, null, text, truncated, null);
            meta = meta with { Kind = QuickPreviewKind.Unsupported };
        }

        ImageSource? shellThumb = null;
        if (iconService is not null)
        {
            shellThumb = await RequestShellPreviewImageAsync(iconService, fullPath, isDirectory: false, lastWriteUtc?.Ticks, cancellationToken);
        }

        return new QuickPreviewPayload(meta, shellThumb, null, false, null);
    }

    private static async Task<ImageSource?> RequestShellPreviewImageAsync(
        IShellIconService iconService,
        string fullPath,
        bool isDirectory,
        long? lastWriteTicks,
        CancellationToken cancellationToken)
    {
        if (!isDirectory)
        {
            var thumb = await AwaitCallbackAsync(
                onDone => iconService.QueueThumbnail(fullPath, preferJumbo: true, knownLastWriteTicks: lastWriteTicks, onCompleted: onDone),
                cancellationToken);
            if (thumb is not null)
                return thumb;
        }

        return await AwaitCallbackAsync(
            onDone => iconService.QueueIcon(fullPath, preferJumbo: true, knownIsDirectory: isDirectory, knownExists: true, onCompleted: onDone),
            cancellationToken);
    }

    private static async Task<ImageSource?> AwaitCallbackAsync(
        Action<Action<ImageSource?>> enqueue,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        try
        {
            enqueue(img => tcs.TrySetResult(img));
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<QuickPreviewPayload> LoadDirectoryPreviewAsync(
        string fullPath,
        string displayName,
        IShellIconService? iconService,
        CancellationToken cancellationToken)
    {
        var (lastWriteUtc, totalCount, listing, truncated) = await Task.Run(() =>
        {
            DateTime? modified = null;
            try
            {
                modified = Directory.GetLastWriteTimeUtc(fullPath);
            }
            catch
            {
                // Ignore
            }

            var dirs = new List<string>();
            var files = new List<string>();
            var total = 0;

            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(fullPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    total++;
                    if (dirs.Count + files.Count < MaxDirectoryEntries)
                    {
                        var name = Path.GetFileName(entry);
                        if (Directory.Exists(entry))
                            dirs.Add($"[DIR]  {name}");
                        else
                            files.Add($"       {name}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Access denied or partial enumeration
            }

            dirs.Sort(StringComparer.OrdinalIgnoreCase);
            files.Sort(StringComparer.OrdinalIgnoreCase);

            var sb = new StringBuilder();
            foreach (var d in dirs)
                sb.AppendLine(d);
            foreach (var f in files)
                sb.AppendLine(f);

            if (total > MaxDirectoryEntries)
                sb.AppendLine($"... (+{total - MaxDirectoryEntries})");

            return (modified, total, sb.ToString().TrimEnd(), total > MaxDirectoryEntries);
        }, cancellationToken);

        ImageSource? folderIcon = null;
        if (iconService is not null)
        {
            folderIcon = await RequestShellPreviewImageAsync(iconService, fullPath, isDirectory: true, lastWriteUtc?.Ticks, cancellationToken);
        }

        var meta = new QuickPreviewMetadata(fullPath, displayName, QuickPreviewKind.Directory, null, lastWriteUtc, null, totalCount);
        return new QuickPreviewPayload(meta, folderIcon, listing, truncated, null);
    }

    private static BitmapSource? TryDecodeImage(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = MaxImageDecodeWidth;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static (string? Text, bool Truncated, bool IsBinary) ReadBoundedText(string path, int maxBytes = MaxPreviewTextBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var totalLen = stream.Length;
            var toRead = (int)Math.Min(totalLen, maxBytes);
            var buffer = new byte[toRead];
            var readTotal = 0;
            while (readTotal < toRead)
            {
                var n = stream.Read(buffer, readTotal, toRead - readTotal);
                if (n <= 0)
                    break;
                readTotal += n;
            }

            // Detect binary files by null byte presence (skip UTF-16 BOM files)
            var isUtf16 = readTotal >= 2 &&
                          ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF));
            if (!isUtf16)
            {
                var sampleLen = Math.Min(readTotal, 4096);
                for (var i = 0; i < sampleLen; i++)
                {
                    if (buffer[i] == 0)
                        return (null, false, true);
                }
            }

            using var ms = new MemoryStream(buffer, 0, readTotal, writable: false);
            using var reader = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            return (text, totalLen > maxBytes, false);
        }
        catch
        {
            return (null, false, false);
        }
    }

    public static string FormatFileSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }
        return idx == 0
            ? $"{(long)value} {units[idx]}"
            : $"{value.ToString("0.##", CultureInfo.CurrentCulture)} {units[idx]}";
    }
}
