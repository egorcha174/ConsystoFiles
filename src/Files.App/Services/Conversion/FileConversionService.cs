// Copyright (c) Consysto
// Licensed under the MIT License.

using System.Diagnostics;
using System.IO;
using System.Text;

namespace Files.App.Services.Conversion;

internal interface IFileConversionProvider
{
    bool IsAvailable { get; }
    bool CanConvert(IReadOnlyList<string> sourcePaths);
    string DisplayName { get; }
    Task<IReadOnlyList<FileConversionResult>> ConvertAsync(IReadOnlyList<string> sourcePaths, CancellationToken cancellationToken = default);
}

internal sealed record FileConversionResult(string SourcePath, string? OutputPath, string? Error)
{
    public bool Succeeded => OutputPath is not null && Error is null;
}

internal static class FileConversionService
{
    private static readonly IFileConversionProvider[] providers =
    [
        new WordToPdfConversionProvider(),
        new RasterImageConversionProvider(".jpg"),
        new RasterImageConversionProvider(".png"),
        new RasterImageConversionProvider(".bmp"),
        new RasterImageConversionProvider(".tiff"),
        new FfmpegImageConversionProvider(".webp", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"),
        new FfmpegImageConversionProvider(".png", ".webp"),
        new FfmpegImageConversionProvider(".jpg", ".webp"),
        new FfmpegImageConversionProvider(".bmp", ".webp"),
        new FfmpegImageConversionProvider(".tiff", ".webp"),
        new CorelRasterConversionProvider(".png", ".svg", ".svgz", ".pdf", ".eps", ".ai", ".cdr"),
        new CorelRasterConversionProvider(".jpg", ".svg", ".svgz", ".pdf", ".eps", ".ai", ".cdr"),
        new BitmapToSvgTraceProvider(BitmapTraceKind.TechnicalLines),
        new BitmapToSvgTraceProvider(BitmapTraceKind.LogoContours),
        new CorelConversionProvider(CorelConversionKind.CdrToDxf),
        new CorelConversionProvider(CorelConversionKind.DxfToCdr),
        new CorelConversionProvider(CorelConversionKind.DxfToSvg),
        new CorelConversionProvider(CorelConversionKind.SvgToDxf),
        new CorelConversionProvider(CorelConversionKind.SvgToPdf),
        new CorelConversionProvider(CorelConversionKind.PdfToSvg),
        new CorelConversionProvider(CorelConversionKind.ImportedVectorToSvg),
        new CorelConversionProvider(CorelConversionKind.ImportedVectorToPdf),
        new InventorToNeutralConversionProvider(InventorNeutralFormat.Step),
        new InventorToNeutralConversionProvider(InventorNeutralFormat.Iges),
        new InventorToNeutralConversionProvider(InventorNeutralFormat.Step, NeutralCadSourceFamily.SolidWorks),
        new InventorToNeutralConversionProvider(InventorNeutralFormat.Iges, NeutralCadSourceFamily.SolidWorks),
        new KompasToNeutralConversionProvider(KompasNeutralFormat.Step),
        new KompasToNeutralConversionProvider(KompasNeutralFormat.Iges),
        new InventorToNeutralConversionProvider(InventorNeutralFormat.Stl),
        new InventorToNeutralConversionProvider(InventorNeutralFormat.Obj),
        new InventorToNeutralConversionProvider(InventorNeutralFormat.Glb),
        new InventorToNeutralConversionProvider(InventorNeutralFormat.Usdz),
        new SketchUpConversionProvider(SketchUpExportFormat.Collada),
        new SketchUpConversionProvider(SketchUpExportFormat.Obj),
        new SketchUpConversionProvider(SketchUpExportFormat.Fbx),
        new SketchUpConversionProvider(SketchUpExportFormat.ThreeDs),
        new SketchUpConversionProvider(SketchUpExportFormat.Dwg),
        new SketchUpConversionProvider(SketchUpExportFormat.Dxf),
    ];

    public static IReadOnlyList<IFileConversionProvider> GetAvailableProviders(IReadOnlyList<string> sourcePaths)
    {
        if (sourcePaths.Count == 0 || sourcePaths.Any(string.IsNullOrWhiteSpace))
            return [];

        return providers.Where(provider => provider.IsAvailable && provider.CanConvert(sourcePaths)).ToArray();
    }
}

internal static class PowerShellComRunner
{
    public static async Task RunAsync(string script, string timeoutMessage, CancellationToken cancellationToken, string? ownedProcessMarkerPath = null, string ownedProcessName = "Inventor")
    {
        var powerShellPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(powerShellPath))
            throw new FileNotFoundException("Windows PowerShell was not found.", powerShellPath);

        var encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = powerShellPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        };
        process.StartInfo.ArgumentList.Add("-NoLogo");
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-STA");
        process.StartInfo.ArgumentList.Add("-EncodedCommand");
        process.StartInfo.ArgumentList.Add(encodedScript);

        if (!process.Start())
            throw new InvalidOperationException("Could not start the conversion process.");

        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            StopOwnedProcess(ownedProcessMarkerPath, ownedProcessName);
            TryDeleteMarker(ownedProcessMarkerPath);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException(timeoutMessage);
        }

        TryDeleteMarker(ownedProcessMarkerPath);
        var errorText = await standardError;
        _ = await standardOutput;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(errorText)
                ? $"Conversion failed (exit code {process.ExitCode})."
                : errorText.Trim());
    }

    private static void StopOwnedProcess(string? markerPath, string processName)
    {
        if (string.IsNullOrWhiteSpace(markerPath) || !File.Exists(markerPath))
            return;

        try
        {
            var marker = File.ReadAllText(markerPath).Split('|');
            if (marker.Length != 3 || !string.Equals(marker[0], "PID", StringComparison.Ordinal))
                return;

            if (!int.TryParse(marker[1], out var processId) || !long.TryParse(marker[2], out var expectedStartTicks))
                return;

            using var ownedProcess = Process.GetProcessById(processId);
            if (!string.Equals(ownedProcess.ProcessName, processName, StringComparison.OrdinalIgnoreCase)
                || ownedProcess.StartTime.ToUniversalTime().Ticks != expectedStartTicks)
                return;

            if (!ownedProcess.HasExited)
            {
                ownedProcess.Kill();
                ownedProcess.WaitForExit(10000);
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        catch (IOException) { }
    }
    private static void TryDeleteMarker(string? markerPath)
    {
        if (string.IsNullOrWhiteSpace(markerPath))
            return;

        try { File.Delete(markerPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}




