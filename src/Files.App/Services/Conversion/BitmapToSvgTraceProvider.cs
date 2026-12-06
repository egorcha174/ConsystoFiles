// Copyright (c) Consysto
// Licensed under the MIT License.

using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Xml;

namespace Files.App.Services.Conversion;

internal enum BitmapTraceKind
{
    TechnicalLines,
    LogoContours,
}

/// <summary>Converts raster images to editable vector paths using CorelDRAW PowerTRACE.</summary>
internal sealed class BitmapToSvgTraceProvider(BitmapTraceKind traceKind) : IFileConversionProvider
{
    private const int SvgFilter = 1345;
    private const int TechnicalTrace = 7;
    private const int LogoTrace = 2;
    private const int DetailLevelPercent = 80;
    private const int Smoothing = 30;
    private static readonly string[] SupportedExtensions = [".png", ".jpg", ".jpeg"];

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

    public string DisplayName => traceKind switch
    {
        BitmapTraceKind.TechnicalLines => "SVG — trace technical lines (CorelDRAW)",
        BitmapTraceKind.LogoContours => "SVG — trace logo / contours (CorelDRAW)",
        _ => throw new ArgumentOutOfRangeException(),
    };

    public bool CanConvert(IReadOnlyList<string> sourcePaths)
        => sourcePaths.Count > 0 && sourcePaths.All(path =>
            File.Exists(path)
            && SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<FileConversionResult>> ConvertAsync(IReadOnlyList<string> sourcePaths, CancellationToken cancellationToken = default)
    {
        var results = new List<FileConversionResult>(sourcePaths.Count);
        foreach (var sourcePath in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? outputPath = null;
            try
            {
                outputPath = GetAvailableOutputPath(sourcePath);
                await ConvertFileAsync(sourcePath, outputPath, cancellationToken);
                ValidateVectorSvg(outputPath);
                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (OperationCanceledException)
            {
                if (outputPath is not null)
                    TryDeleteOutput(outputPath);
                throw;
            }
            catch (Exception error)
            {
                if (outputPath is not null)
                    TryDeleteOutput(outputPath);
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
        }

        return results;
    }

    private async Task ConvertFileAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        var traceType = traceKind switch
        {
            BitmapTraceKind.TechnicalLines => TechnicalTrace,
            BitmapTraceKind.LogoContours => LogoTrace,
            _ => throw new ArgumentOutOfRangeException(),
        };

        var script = $$"""
            On Error Resume Next
            Dim corel, document, page, bitmapShape, bitmap, traceSettings, exportFilter
            Dim bitmapWidth, bitmapHeight, curveCount, nodeCount
            Set corel = Nothing
            Set document = Nothing
            Set page = Nothing
            Set bitmapShape = Nothing
            Set bitmap = Nothing
            Set traceSettings = Nothing
            Set exportFilter = Nothing

            Set corel = CreateObject("CorelDRAW.Application")
            If Err.Number <> 0 Then Fail "Could not start CorelDRAW"
            corel.Visible = False
            If Err.Number <> 0 Then Fail "Could not configure CorelDRAW"

            Set document = corel.OpenDocument("{{Escape(sourcePath)}}")
            If Err.Number <> 0 Then Fail "Could not open the source image in CorelDRAW"
            If document Is Nothing Then Fail "CorelDRAW returned an empty document"
            If document.Pages.Count <> 1 Then Fail "The source image contains multiple pages; tracing is limited to one page."

            document.Unit = 3
            If Err.Number <> 0 Then Fail "Could not set millimeter units"
            Set page = document.Pages(1)
            If Err.Number <> 0 Then Fail "Could not access the source image page"
            If page.Shapes.Count <> 1 Then Fail "The source image did not import as one bitmap object"

            Set bitmapShape = page.Shapes(1)
            If Err.Number <> 0 Then Fail "Could not access the source bitmap"
            If bitmapShape.Type <> 5 Then Fail "The source did not import as a bitmap object"
            bitmapWidth = CDbl(bitmapShape.SizeWidth)
            bitmapHeight = CDbl(bitmapShape.SizeHeight)
            If Err.Number <> 0 Then Fail "Could not read the bitmap dimensions"
            If bitmapWidth <= 0 Or bitmapHeight <= 0 Then Fail "The source bitmap has invalid dimensions"

            page.SetSize bitmapWidth, bitmapHeight
            If Err.Number <> 0 Then Fail "Could not match the SVG page to the bitmap dimensions"
            bitmapShape.Move page.SizeWidth / 2 - bitmapShape.CenterX, page.SizeHeight / 2 - bitmapShape.CenterY
            If Err.Number <> 0 Then Fail "Could not center the source bitmap on the SVG page"

            Set bitmap = bitmapShape.Bitmap
            If Err.Number <> 0 Then Fail "Could not access the bitmap tracing interface"
            Set traceSettings = bitmap.Trace(CLng({{traceType}}))
            If Err.Number <> 0 Then Fail "CorelDRAW PowerTRACE could not initialize bitmap tracing"
            If traceSettings Is Nothing Then Fail "CorelDRAW returned empty PowerTRACE settings"

            traceSettings.DetailLevelPercent = CLng({{DetailLevelPercent}})
            traceSettings.Smoothing = CLng({{Smoothing}})
            traceSettings.RemoveBackground = True
            traceSettings.RemoveEntireBackColor = False
            traceSettings.DeleteOriginalObject = True
            If Err.Number <> 0 Then Fail "Could not configure PowerTRACE settings"
            traceSettings.ApplyChanges
            If Err.Number <> 0 Then Fail "CorelDRAW could not apply the PowerTRACE settings"
            curveCount = traceSettings.CurveCount
            nodeCount = traceSettings.NodeCount
            If Err.Number <> 0 Then Fail "Could not inspect PowerTRACE results"
            If curveCount <= 0 Or nodeCount <= 0 Then Fail "PowerTRACE did not detect vector contours in the source image"

            traceSettings.Finish
            If Err.Number <> 0 Then Fail "CorelDRAW failed while generating vector contours"
            If page.Shapes.Count <= 0 Then Fail "PowerTRACE generated no vector objects"

            Set exportFilter = document.ExportEx("{{Escape(outputPath)}}", CLng({{SvgFilter}}), CLng(0), Nothing, Nothing)
            If Err.Number <> 0 Then Fail "Could not initialize SVG export"
            If exportFilter Is Nothing Then Fail "CorelDRAW returned an empty SVG export filter"
            exportFilter.Finish
            If Err.Number <> 0 Then Fail "CorelDRAW failed while exporting traced vectors to SVG"

            document.Close
            If Err.Number <> 0 Then Fail "Could not close the traced document"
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

        await VisualBasicComRunner.RunAsync(script, "CorelDRAW PowerTRACE did not finish tracing within five minutes.", cancellationToken);
    }

    private static void ValidateVectorSvg(string outputPath)
    {
        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
            throw new InvalidOperationException("CorelDRAW did not create an SVG file.");

        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(outputPath, settings);
        var hasSvgRoot = false;
        var hasVectorGeometry = false;
        var hasEmbeddedImage = false;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
                continue;

            if (reader.Depth == 0)
                hasSvgRoot = reader.LocalName == "svg";

            if (reader.LocalName is "path" or "polygon" or "polyline" or "rect" or "circle" or "ellipse" or "line")
                hasVectorGeometry = true;
            else if (reader.LocalName == "image")
                hasEmbeddedImage = true;
        }

        if (!hasSvgRoot || !hasVectorGeometry || hasEmbeddedImage)
            throw new InvalidOperationException("The exported SVG does not contain only editable vector geometry. The conversion was rejected.");
    }

    private static void TryDeleteOutput(string outputPath)
    {
        try { File.Delete(outputPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string GetAvailableOutputPath(string sourcePath)
    {
        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 0; ; index++)
        {
            var suffix = index == 0 ? string.Empty : $" ({index})";
            var candidate = Path.Combine(directory, $"{name}{suffix}.svg");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    private static string Escape(string value) => value.Replace("\"", "\"\"", StringComparison.Ordinal);
}