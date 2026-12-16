// Consysto fork: CAD thumbnails with optional overall dimensions.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Consysto.CadPreview;
using Consysto.CadPreview.Annotations;
using Consysto.CadPreview.Nesting;
using Consysto.CadPreview.WinUI;
using Microsoft.Extensions.Logging;
using Windows.Storage;

namespace Files.App.Cad
{
    public static class CadThumbnailService
    {
        private const uint MinimumSize = 48;
        private const long MaximumFileBytes = 64 * 1024 * 1024;
        private const string CacheVersion = "v2";

        private static bool areDimensionsVisible;
        private static double dimensionTextScale = 1.0;
        private static readonly SemaphoreSlim renderGate = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 2));

        private static readonly Lazy<string> cacheDirectory = new(() =>
        {
            var root = SystemIO.Path.Combine(AppStorage.LocalCacheFolderPath, "cad-thumbnails");
            var version = AppStorage.PackageVersion;
            var name = $"{CacheVersion}-{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
            var directory = SystemIO.Path.Combine(root, name);
            SystemIO.Directory.CreateDirectory(directory);
            _ = Task.Run(() => RemoveStaleCache(root, name));
            return directory;
        });

        public static event EventHandler? DimensionsVisibilityChanged;

        public static bool AreDimensionsVisible => areDimensionsVisible;

        public static void SetDimensionsVisible(bool visible)
        {
            if (areDimensionsVisible == visible)
                return;

            areDimensionsVisible = visible;
            DimensionsVisibilityChanged?.Invoke(null, EventArgs.Empty);
        }

        public static double DimensionTextScale => dimensionTextScale;

        public static void SetDimensionTextScale(double scale)
        {
            double clamped = Math.Round(Math.Clamp(scale, 0.5, 2.5), 2);
            if (Math.Abs(dimensionTextScale - clamped) < 0.005)
                return;

            dimensionTextScale = clamped;
            if (areDimensionsVisible)
                DimensionsVisibilityChanged?.Invoke(null, EventArgs.Empty);
        }

        public static bool IsDimensionSupported(string? extension)
            => extension is not null
                && (extension.Equals(".dxf", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".dwg", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".lxds", StringComparison.OrdinalIgnoreCase));

        private static void RemoveStaleCache(string root, string current)
        {
            try
            {
                foreach (var file in SystemIO.Directory.EnumerateFiles(root, "*.png"))
                    try { SystemIO.File.Delete(file); } catch (SystemIO.IOException) { } catch (UnauthorizedAccessException) { }

                foreach (var folder in SystemIO.Directory.EnumerateDirectories(root))
                {
                    if (!string.Equals(SystemIO.Path.GetFileName(folder), current, StringComparison.OrdinalIgnoreCase))
                    {
                        try { SystemIO.Directory.Delete(folder, recursive: true); }
                        catch (SystemIO.IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }
            catch (Exception)
            {
                // A cache that cannot be tidied only costs disk space.
            }
        }

        public static bool IsSupported(string? extension)
            => CadPreviewSetup.IsSupported(extension);

        public static async Task<byte[]?> GetThumbnailAsync(string path, uint size)
        {
            if (size < MinimumSize)
                return null;

            try
            {
                var file = new SystemIO.FileInfo(path);
                if (!file.Exists || file.Length > MaximumFileBytes && !Consysto.CadPreview.Print.GcodeReader.IsSupported(file.Extension))
                    return null;

                bool showDimensions = AreDimensionsVisible && IsDimensionSupported(file.Extension);
                var annotationDocument = await DimensionAnnotationStore.LoadAsync(path);
                bool hasHorizontal = annotationDocument?.Dimensions.Any(d => d.Space == AnnotationSpace.Drawing2D && d.Kind == DimensionKind.Horizontal) ?? false;
                bool hasVertical = annotationDocument?.Dimensions.Any(d => d.Space == AnnotationSpace.Drawing2D && d.Kind == DimensionKind.Vertical) ?? false;
                bool needsOverallDimensions = showDimensions && !(hasHorizontal && hasVertical);
                var cachePath = SystemIO.Path.Combine(cacheDirectory.Value, CacheKey(file, size, annotationDocument, showDimensions) + ".png");

                if (!needsOverallDimensions && SystemIO.File.Exists(cachePath))
                    return await SystemIO.File.ReadAllBytesAsync(cachePath);

                await renderGate.WaitAsync();
                try
                {
                    var content = await Task.Run(() => CadPreviewSource.LoadThumbnail(path, MaximumFileBytes));

                    if (needsOverallDimensions && content.Drawing is { } drawing)
                    {
                        var dimensions = OverallDimensionFactory.Create(drawing);
                        if (dimensions.Length == 2)
                        {
                            annotationDocument = (annotationDocument ?? new DimensionAnnotationDocument { SourceIdentity = file.FullName }) with
                            {
                                SourceIdentity = file.FullName,
                                Dimensions = [.. (annotationDocument?.Dimensions ?? []).Where(d => d.Space != AnnotationSpace.Drawing2D || d.Kind is not (DimensionKind.Horizontal or DimensionKind.Vertical or DimensionKind.Overall)), .. dimensions],
                            };
                            await DimensionAnnotationStore.SaveAsync(path, annotationDocument);
                        }
                    }

                    cachePath = SystemIO.Path.Combine(cacheDirectory.Value, CacheKey(file, size, annotationDocument, showDimensions) + ".png");
                    if (SystemIO.File.Exists(cachePath))
                        return await SystemIO.File.ReadAllBytesAsync(cachePath);

                    var renderAnnotations = annotationDocument is null
                        ? null
                        : annotationDocument with { AreDimensionsVisible = showDimensions };

                    byte[]? png = content switch
                    {
                        { Drawing: { } drawingForRender } => await CadThumbnailRenderer.RenderDrawingAsync(drawingForRender, (int)size, renderAnnotations, dimensionTextScale),
                        { Mesh: { } mesh } => await CadThumbnailRenderer.RenderMeshAsync(mesh, (int)size),
                        { Image: { } image } => await CadThumbnailRenderer.RenderImageAsync(image, (int)size),
                        { Drawn: { Kind: HostDrawnKind.PdfPage } pdf } => await CadThumbnailRenderer.RenderPdfPageAsync(pdf.Path, (int)size),
                        { Drawn: { Kind: HostDrawnKind.Svg } svg } => await CadThumbnailRenderer.RenderSvgAsync(svg.Path, (int)size),
                        _ => null,
                    };

                    if (png is not null)
                        await SystemIO.File.WriteAllBytesAsync(cachePath, png);

                    return png;
                }
                finally
                {
                    renderGate.Release();
                }
            }
            catch (Exception ex)
            {
                App.Logger.LogWarning(ex, "CAD thumbnail rendering failed");
                return null;
            }
        }

        private static string CacheKey(SystemIO.FileInfo file, uint size, DimensionAnnotationDocument? annotations, bool showDimensions)
        {
            var annotationHash = annotations is null
                ? "none"
                : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(annotations, DimensionAnnotationJsonContext.Default.DimensionAnnotationDocument))));
            string dependencies = file.Extension.Equals(".cnest", StringComparison.OrdinalIgnoreCase)
                ? NestingPreviewReader.GetDependencyCacheIdentity(file.FullName)
                : string.Empty;
            var identity = $"{file.FullName.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{dependencies}|{size}|{annotationHash}|{(showDimensions ? 1 : 0)}|{dimensionTextScale:F2}|{CacheVersion}";
            return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(identity)));
        }
    }
}
