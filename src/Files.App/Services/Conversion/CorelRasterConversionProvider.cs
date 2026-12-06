// Copyright (c) Consysto
// Licensed under the MIT License.

using Microsoft.Win32;
using System.Diagnostics;
using System.IO;

namespace Files.App.Services.Conversion;

/// <summary>Rasterizes vector and document formats through the installed CorelDRAW import filters.</summary>
internal sealed class CorelRasterConversionProvider : IFileConversionProvider
{
    private const int PngFilter = 802;
    private const int JpegFilter = 774;
    private const int CurrentPage = 1;
    private readonly string outputExtension;
    private readonly int outputFilter;
    private readonly string[] inputExtensions;

    public CorelRasterConversionProvider(string outputExtension, params string[] inputExtensions)
    {
        this.outputExtension = outputExtension.ToLowerInvariant();
        outputFilter = this.outputExtension switch
        {
            ".png" => PngFilter,
            ".jpg" or ".jpeg" => JpegFilter,
            _ => throw new ArgumentOutOfRangeException(nameof(outputExtension)),
        };
        this.inputExtensions = inputExtensions.Select(extension => extension.ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (this.inputExtensions.Length == 0 || this.inputExtensions.Any(extension => extension is not (".svg" or ".svgz" or ".pdf" or ".eps" or ".ai" or ".cdr")))
            throw new ArgumentException("Unsupported vector/document input extension.", nameof(inputExtensions));
    }

    public bool IsAvailable
    {
        get
        {
            using var registration = Registry.ClassesRoot.OpenSubKey(@"CorelDRAW.Application\CLSID");
            if (registration?.GetValue(null) is not string)
                return false;

            var processes = Process.GetProcessesByName("CorelDRW");
            try { return processes.Length == 0; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }

    public string DisplayName => $"{outputExtension.TrimStart('.').ToUpperInvariant()} (CorelDRAW)";

    public bool CanConvert(IReadOnlyList<string> sourcePaths)
        => sourcePaths.Count > 0 && sourcePaths.All(path =>
            File.Exists(path)
            && inputExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
            && !string.Equals(Path.GetExtension(path), outputExtension, StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<FileConversionResult>> ConvertAsync(IReadOnlyList<string> sourcePaths, CancellationToken cancellationToken = default)
    {
        var results = new List<FileConversionResult>(sourcePaths.Count);
        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var outputPath = GetAvailableOutputPath(sourcePath);
                await ConvertFileAsync(sourcePath, outputPath, cancellationToken);
                if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                    throw new InvalidOperationException($"CorelDRAW did not create a valid {outputExtension} image.");
                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
        }
        return results;
    }

    private async Task ConvertFileAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        var script = $$"""
            On Error Resume Next
            Dim corel, document, exportFilter, exportOptions, pageCount
            Set corel = Nothing
            Set document = Nothing
            Set exportFilter = Nothing
            Set exportOptions = Nothing

            Set corel = CreateObject("CorelDRAW.Application")
            If Err.Number <> 0 Then Fail "Could not start CorelDRAW"
            corel.Visible = False
            If Err.Number <> 0 Then Fail "Could not configure CorelDRAW"

            Set document = corel.OpenDocument("{{Escape(sourcePath)}}")
            If Err.Number <> 0 Then Fail "Could not open the source file in CorelDRAW"
            If document Is Nothing Then Fail "CorelDRAW returned an empty document"

            pageCount = document.Pages.Count
            If Err.Number <> 0 Then Fail "Could not inspect the source document pages"
            If pageCount <> 1 Then Fail "The source contains multiple pages. Multi-page raster export is not enabled yet; no pages were silently discarded."

            Set exportOptions = corel.CreateStructExportOptions()
            If Err.Number <> 0 Then Fail "Could not create raster export options"
            exportOptions.ImageType = CLng(4)
            exportOptions.ResolutionX = CLng(300)
            exportOptions.ResolutionY = CLng(300)
            exportOptions.AntiAliasingType = CLng(1)
            exportOptions.Overwrite = False
            exportOptions.Transparent = {{(outputExtension == ".png" ? "True" : "False")}}
            If Err.Number <> 0 Then Fail "Could not configure raster export options"

            Set exportFilter = document.ExportEx("{{Escape(outputPath)}}", CLng({{outputFilter}}), CLng({{CurrentPage}}), exportOptions, Nothing)
            If Err.Number <> 0 Then Fail "Could not initialize the raster export filter"
            If exportFilter Is Nothing Then Fail "CorelDRAW returned an empty raster export filter"
            exportFilter.Finish
            If Err.Number <> 0 Then Fail "CorelDRAW failed while exporting the raster image"

            document.Close
            If Err.Number <> 0 Then Fail "Could not close the converted document"
            corel.Quit
            If Err.Number <> 0 Then Fail "Could not close CorelDRAW"
            WScript.Quit 0

            Sub Fail(stage)
                Dim errorNumber, errorDescription
                errorNumber = Err.Number
                errorDescription = Err.Description
                Err.Clear
                If Not (document Is Nothing) Then document.Close
                Err.Clear
                If Not (corel Is Nothing) Then corel.Quit
                WScript.Echo "ERROR: " & stage & " (0x" & Hex(errorNumber) & "): " & errorDescription
                WScript.Quit 1
            End Sub
            """;

        await VisualBasicComRunner.RunAsync(script, $"CorelDRAW did not finish the conversion to {outputExtension} within five minutes.", cancellationToken);
    }

    private string GetAvailableOutputPath(string sourcePath)
    {
        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 0; ; index++)
        {
            var suffix = index == 0 ? string.Empty : $" ({index})";
            var candidate = Path.Combine(directory, $"{name}{suffix}{outputExtension}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    private static string Escape(string value) => value.Replace("\"", "\"\"", StringComparison.Ordinal);
}
