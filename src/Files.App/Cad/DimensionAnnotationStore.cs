using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Consysto.CadPreview.Annotations;

namespace Files.App.Cad;

/// <summary>Stores CAD dimension annotations beside application data, never inside or beside the source file.</summary>
internal static class DimensionAnnotationStore
{
    private const long MaximumDocumentBytes = 16 * 1024 * 1024;
    private static string GetPath(string sourcePath)
    {
        var identity = Path.GetFullPath(sourcePath).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var root = Path.Combine(AppStorage.LocalFolderPath, "cad-dimensions");
        Directory.CreateDirectory(root);
        return Path.Combine(root, key + ".json");
    }

    public static async Task<DimensionAnnotationDocument?> LoadAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        var path = GetPath(sourcePath);
        if (!File.Exists(path))
            return null;
        var info = new FileInfo(path);
        if (info.Length <= 0 || info.Length > MaximumDocumentBytes)
            throw new InvalidDataException("Saved CAD annotations have an invalid file size.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var document = await JsonSerializer.DeserializeAsync(stream, DimensionAnnotationJsonContext.Default.DimensionAnnotationDocument, cancellationToken);
        if (document is null)
            return null;
        document.Validate();
        if (!string.Equals(document.SourceIdentity, Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Saved annotations belong to a different source file.");
        return document;
    }

    public static async Task SaveAsync(string sourcePath, DimensionAnnotationDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentNullException.ThrowIfNull(document);
        var fullPath = Path.GetFullPath(sourcePath);
        if (!string.Equals(document.SourceIdentity, fullPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Annotation source identity does not match the requested file.");
        document.Validate();

        var path = GetPath(fullPath);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, document, DimensionAnnotationJsonContext.Default.DimensionAnnotationDocument, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            if (new FileInfo(temporary).Length > MaximumDocumentBytes)
                throw new InvalidDataException("Saved CAD annotations exceed the 16 MB limit.");
            if (File.Exists(path))
                File.Replace(temporary, path, null, ignoreMetadataErrors: true);
            else
                File.Move(temporary, path);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }
}
