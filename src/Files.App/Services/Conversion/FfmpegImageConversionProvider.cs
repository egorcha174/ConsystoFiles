// Copyright (c) Consysto
// Licensed under the MIT License.

using System.Diagnostics;
using System.IO;

namespace Files.App.Services.Conversion;

/// <summary>Optional modern image codecs provided by an installed FFmpeg executable.</summary>
internal sealed class FfmpegImageConversionProvider : IFileConversionProvider
{
    private static readonly HashSet<string> SupportedInputs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".webp", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"
    };

    private readonly string outputExtension;
    private readonly string[] inputExtensions;

    public FfmpegImageConversionProvider(string outputExtension, params string[] inputExtensions)
    {
        this.outputExtension = outputExtension.ToLowerInvariant();
        if (this.outputExtension is not (".webp" or ".jpg" or ".png" or ".bmp" or ".tiff"))
            throw new ArgumentOutOfRangeException(nameof(outputExtension));
        this.inputExtensions = inputExtensions.Select(extension => extension.ToLowerInvariant()).ToArray();
        if (this.inputExtensions.Length == 0 || this.inputExtensions.Any(extension => !SupportedInputs.Contains(extension)))
            throw new ArgumentException("Unsupported input image extension.", nameof(inputExtensions));
    }

    public bool IsAvailable => ResolveFfmpegPath() is not null && ResolveFfprobePath() is not null;

    public string DisplayName => $"{outputExtension.TrimStart('.').ToUpperInvariant()} (FFmpeg)";

    public bool CanConvert(IReadOnlyList<string> sourcePaths)
        => sourcePaths.Count > 0 && sourcePaths.All(path =>
            File.Exists(path)
            && inputExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
            && !string.Equals(Path.GetExtension(path), outputExtension, StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<FileConversionResult>> ConvertAsync(
        IReadOnlyList<string> sourcePaths,
        CancellationToken cancellationToken = default)
    {
        var ffmpegPath = ResolveFfmpegPath()
            ?? throw new FileNotFoundException("FFmpeg is not installed or could not be located.");
        var ffprobePath = ResolveFfprobePath()
            ?? throw new FileNotFoundException("FFprobe is required to verify that animated images are not flattened silently.");
        var results = new List<FileConversionResult>(sourcePaths.Count);

        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? temporaryPath = null;
            try
            {
                await EnsureSingleFrameAsync(ffprobePath, sourcePath, cancellationToken);
                var directory = Path.GetDirectoryName(sourcePath)!;
                temporaryPath = Path.Combine(directory, $".consysto-{Guid.NewGuid():N}{outputExtension}");
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = ffmpegPath,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                    }
                };
                process.StartInfo.ArgumentList.Add("-hide_banner");
                process.StartInfo.ArgumentList.Add("-loglevel");
                process.StartInfo.ArgumentList.Add("error");
                process.StartInfo.ArgumentList.Add("-nostdin");
                process.StartInfo.ArgumentList.Add("-i");
                process.StartInfo.ArgumentList.Add(sourcePath);
                process.StartInfo.ArgumentList.Add("-map");
                process.StartInfo.ArgumentList.Add("0:v:0");
                process.StartInfo.ArgumentList.Add("-frames:v");
                process.StartInfo.ArgumentList.Add("1");
                process.StartInfo.ArgumentList.Add("-y");
                if (outputExtension == ".jpg")
                {
                    process.StartInfo.ArgumentList.Add("-q:v");
                    process.StartInfo.ArgumentList.Add("2");
                }
                process.StartInfo.ArgumentList.Add(temporaryPath);

                if (!process.Start())
                    throw new InvalidOperationException("FFmpeg could not be started.");

                var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
                var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TimeoutException("Image conversion timed out after two minutes.");
                }

                var error = await errorTask;
                _ = await outputTask;
                if (process.ExitCode != 0)
                    throw new InvalidDataException(string.IsNullOrWhiteSpace(error)
                        ? $"FFmpeg failed with exit code {process.ExitCode}."
                        : error.Trim());

                if (!File.Exists(temporaryPath) || new FileInfo(temporaryPath).Length == 0)
                    throw new InvalidDataException("FFmpeg did not create a valid output image.");

                var outputPath = MoveToAvailableOutputPath(temporaryPath, sourcePath);
                temporaryPath = null;
                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
            finally
            {
                if (temporaryPath is not null)
                {
                    try { File.Delete(temporaryPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        return results;
    }

    private string MoveToAvailableOutputPath(string temporaryPath, string sourcePath)
    {
        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 0; ; index++)
        {
            var suffix = index == 0 ? string.Empty : $" ({index})";
            var candidate = Path.Combine(directory, $"{name}{suffix}{outputExtension}");
            try
            {
                File.Move(temporaryPath, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // A concurrent conversion or another application created this name. Keep it and retry.
            }
        }
    }

    private static async Task EnsureSingleFrameAsync(string ffprobePath, string sourcePath, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffprobePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            }
        };
        foreach (var argument in new[]
        {
            "-v", "error", "-count_frames", "-select_streams", "v:0",
            "-show_entries", "stream=nb_read_frames", "-of", "default=noprint_wrappers=1:nokey=1", sourcePath
        })
            process.StartInfo.ArgumentList.Add(argument);

        if (!process.Start())
            throw new InvalidOperationException("FFprobe could not be started.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Image inspection timed out after two minutes.");
        }

        var output = (await outputTask).Trim();
        var error = await errorTask;
        if (process.ExitCode != 0 || !int.TryParse(output, out var frameCount) || frameCount < 1)
            throw new InvalidDataException(string.IsNullOrWhiteSpace(error)
                ? "FFprobe could not determine the image frame count."
                : error.Trim());
        if (frameCount > 1)
            throw new NotSupportedException("Animated images are not converted to a still image. The source file was left unchanged.");
    }

    private static string? ResolveFfprobePath()
    {
        var appLocal = Path.Combine(AppContext.BaseDirectory, "ffprobe.exe");
        if (File.Exists(appLocal))
            return appLocal;
        var ffmpegPath = ResolveFfmpegPath();
        if (ffmpegPath is not null)
        {
            var sibling = Path.Combine(Path.GetDirectoryName(ffmpegPath)!, "ffprobe.exe");
            if (File.Exists(sibling))
                return sibling;
        }
        return null;
    }

    private static string? ResolveFfmpegPath()
    {
        var appLocal = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(appLocal))
            return appLocal;

        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return null;

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "ffmpeg.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException) { }
            catch (PathTooLongException) { }
        }

        return null;
    }
}
