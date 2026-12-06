// Copyright (c) Consysto
// Licensed under the MIT License.

using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace Files.App.Services.Conversion;

/// <summary>Converts common raster image formats using the Windows GDI+ codecs.</summary>
internal sealed class RasterImageConversionProvider : IFileConversionProvider
{
    private enum RasterFormat
    {
        Jpeg,
        Png,
        Bitmap,
        Tiff,
    }

    private readonly RasterFormat outputFormat;

    public RasterImageConversionProvider(string outputExtension)
    {
        outputFormat = outputExtension.ToLowerInvariant() switch
        {
            ".jpg" => RasterFormat.Jpeg,
            ".png" => RasterFormat.Png,
            ".bmp" => RasterFormat.Bitmap,
            ".tiff" => RasterFormat.Tiff,
            _ => throw new ArgumentOutOfRangeException(nameof(outputExtension)),
        };
    }

    public bool IsAvailable => OperatingSystem.IsWindows();

    private string OutputExtension => outputFormat switch
    {
        RasterFormat.Jpeg => ".jpg",
        RasterFormat.Png => ".png",
        RasterFormat.Bitmap => ".bmp",
        RasterFormat.Tiff => ".tiff",
        _ => throw new ArgumentOutOfRangeException(),
    };

    public string DisplayName => $"{outputFormat switch
    {
        RasterFormat.Jpeg => "JPG",
        RasterFormat.Png => "PNG",
        RasterFormat.Bitmap => "BMP",
        RasterFormat.Tiff => "TIFF",
        _ => throw new ArgumentOutOfRangeException(),
    }} ({OutputExtension})";

    public bool CanConvert(IReadOnlyList<string> sourcePaths)
        => sourcePaths.Count > 0 && sourcePaths.All(path =>
            File.Exists(path)
            && TryGetSourceFormat(Path.GetExtension(path), out var sourceFormat)
            && sourceFormat != outputFormat);

    public async Task<IReadOnlyList<FileConversionResult>> ConvertAsync(
        IReadOnlyList<string> sourcePaths,
        CancellationToken cancellationToken = default)
    {
        var results = new List<FileConversionResult>(sourcePaths.Count);
        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? outputPath = null;
            try
            {
                using var source = Image.FromFile(sourcePath, useEmbeddedColorManagement: true);
                EnsureSingleFrame(source);

                var outputFile = CreateAvailableOutputFile(sourcePath);
                outputPath = outputFile.Path;
                await using var output = outputFile.Stream;
                if (outputFormat == RasterFormat.Jpeg)
                {
                    using var flattened = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb);
                    flattened.SetResolution(source.HorizontalResolution, source.VerticalResolution);
                    using (var graphics = Graphics.FromImage(flattened))
                    {
                        graphics.Clear(Color.White);
                        graphics.DrawImage(source, 0, 0, source.Width, source.Height);
                    }
                    flattened.Save(output, ImageFormat.Jpeg);
                }
                else
                {
                    source.Save(output, GetImageFormat(outputFormat));
                }

                await output.FlushAsync(cancellationToken);
                if (new FileInfo(outputPath).Length == 0)
                    throw new InvalidOperationException($"The image encoder did not create a valid {OutputExtension} file.");

                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (Exception error)
            {
                if (outputPath is not null)
                {
                    try { File.Delete(outputPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
        }

        return results;
    }

    private (string Path, FileStream Stream) CreateAvailableOutputFile(string sourcePath)
    {
        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 0; ; index++)
        {
            var suffix = index == 0 ? string.Empty : $" ({index})";
            var candidate = Path.Combine(directory, $"{name}{suffix}{OutputExtension}");
            try
            {
                return (candidate, new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None));
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Keep the existing file; try the next available name.
            }
        }
    }

    private static void EnsureSingleFrame(Image image)
    {
        foreach (var dimensionId in image.FrameDimensionsList)
        {
            var dimension = new FrameDimension(dimensionId);
            if (image.GetFrameCount(dimension) > 1)
                throw new NotSupportedException("Multi-page or animated images are not supported yet. The source file was left unchanged.");
        }
    }

    private static ImageFormat GetImageFormat(RasterFormat format) => format switch
    {
        RasterFormat.Png => ImageFormat.Png,
        RasterFormat.Bitmap => ImageFormat.Bmp,
        RasterFormat.Tiff => ImageFormat.Tiff,
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    private static bool TryGetSourceFormat(string extension, out RasterFormat format)
    {
        format = extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => RasterFormat.Jpeg,
            ".png" => RasterFormat.Png,
            ".bmp" => RasterFormat.Bitmap,
            ".tif" or ".tiff" => RasterFormat.Tiff,
            _ => (RasterFormat)(-1),
        };
        return Enum.IsDefined(format);
    }
}
