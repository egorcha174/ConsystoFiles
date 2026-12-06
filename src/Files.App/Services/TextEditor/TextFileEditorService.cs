// Copyright (c) Consysto
// Licensed under the MIT License.

using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Files.App.Services.TextEditor;

internal sealed record TextFileDocument(
    string Text,
    Encoding Encoding,
    bool HasPreamble,
    string NewLine,
    long OriginalLength,
    DateTime OriginalLastWriteTimeUtc,
    byte[] OriginalHash);

internal static class TextFileEditorService
{
    private const long MaximumFileSize = 16 * 1024 * 1024;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".json", ".jsonc", ".xml", ".xaml", ".resw",
        ".html", ".htm", ".css", ".js", ".ts", ".jsx", ".tsx", ".cs", ".csx",
        ".vb", ".py", ".ps1", ".bat", ".cmd", ".sh", ".sql", ".ini", ".cfg",
        ".conf", ".toml", ".yaml", ".yml", ".csv", ".tsv", ".log", ".sln",
        ".csproj", ".props", ".targets", ".editorconfig", ".gitignore", ".gitattributes",
        ".env", ".properties", ".reg",
    };

    public static bool IsSupported(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        return SupportedExtensions.Contains(Path.GetExtension(path))
            || SupportedExtensions.Contains(Path.GetFileName(path));
    }

    public static async Task<TextFileDocument> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (info.Length > MaximumFileSize)
            throw new IOException("Text files larger than 16 MB are not opened in the built-in editor.");

        var originalLength = info.Length;
        var originalLastWriteTimeUtc = info.LastWriteTimeUtc;
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        info.Refresh();
        if (info.Length != originalLength || info.LastWriteTimeUtc != originalLastWriteTimeUtc)
            throw new TextFileChangedException();

        var (encoding, hasPreamble, offset) = DetectEncoding(bytes);
        var text = encoding.GetString(bytes, offset, bytes.Length - offset);
        var newLine = text.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : text.Contains('\r') ? "\r" : "\n";
        text = NormalizeNewLines(text);

        return new TextFileDocument(
            text,
            encoding,
            hasPreamble,
            newLine,
            originalLength,
            originalLastWriteTimeUtc,
            SHA256.HashData(bytes));
    }

    public static async Task SaveAsync(string path, string text, TextFileDocument original, CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists || info.Length != original.OriginalLength || info.LastWriteTimeUtc != original.OriginalLastWriteTimeUtc)
            throw new TextFileChangedException();

        var currentBytes = await File.ReadAllBytesAsync(path, cancellationToken);
        if (!SHA256.HashData(currentBytes).AsSpan().SequenceEqual(original.OriginalHash))
            throw new TextFileChangedException();

        var normalized = NormalizeNewLines(text);
        if (original.NewLine != "\n")
            normalized = normalized.Replace("\n", original.NewLine, StringComparison.Ordinal);

        var content = original.Encoding.GetBytes(normalized);
        byte[] bytes;
        if (original.HasPreamble)
        {
            var preamble = original.Encoding.GetPreamble();
            bytes = new byte[preamble.Length + content.Length];
            preamble.CopyTo(bytes, 0);
            content.CopyTo(bytes, preamble.Length);
        }
        else
        {
            bytes = content;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.consysto-tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            info.Refresh();
            if (!info.Exists || info.Length != original.OriginalLength || info.LastWriteTimeUtc != original.OriginalLastWriteTimeUtc)
                throw new TextFileChangedException();

            var latestBytes = await File.ReadAllBytesAsync(path, cancellationToken);
            if (!SHA256.HashData(latestBytes).AsSpan().SequenceEqual(original.OriginalHash))
                throw new TextFileChangedException();

            File.Replace(temporaryPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string NormalizeNewLines(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static (Encoding Encoding, bool HasPreamble, int Offset) DetectEncoding(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }))
            return (new UTF32Encoding(false, true, true), true, 4);
        if (bytes.AsSpan().StartsWith(new byte[] { 0x00, 0x00, 0xFE, 0xFF }))
            return (new UTF32Encoding(true, true, true), true, 4);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
            return (new UTF8Encoding(true, true), true, 3);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }))
            return (new UnicodeEncoding(false, true, true), true, 2);
        if (bytes.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF }))
            return (new UnicodeEncoding(true, true, true), true, 2);

        var utf8 = new UTF8Encoding(false, true);
        try
        {
            _ = utf8.GetString(bytes);
            return (utf8, false, 0);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var ansi = Encoding.GetEncoding(
                CultureInfo.CurrentCulture.TextInfo.ANSICodePage,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            return (ansi, false, 0);
        }
    }
}

internal sealed class TextFileChangedException : IOException
{
    public TextFileChangedException() : base() { }
}
