// Copyright (c) Consysto
// Licensed under the MIT License.

using Microsoft.Win32;
using System.Diagnostics;
using System.IO;

namespace Files.App.Services.Conversion;

internal enum CorelConversionKind
{
    CdrToDxf,
    DxfToCdr,
    DxfToSvg,
    SvgToDxf,
    SvgToPdf,
    PdfToSvg,
    ImportedVectorToSvg,
    ImportedVectorToPdf,
}

/// <summary>Conversions through CorelDRAW's installed import/export filters.</summary>
internal sealed class CorelConversionProvider : IFileConversionProvider
{
    private const int DxfFilter = 1296;
    private const int SvgFilter = 1345;
    private readonly CorelConversionKind kind;

    public CorelConversionProvider(CorelConversionKind kind) => this.kind = kind;

    public bool IsAvailable
    {
        get
        {
            if (kind == CorelConversionKind.DxfToSvg)
                return true;

            using var registration = Registry.ClassesRoot.OpenSubKey(@"CorelDRAW.Application\CLSID");
            if (registration?.GetValue(null) is not string)
                return false;

            var runningProcesses = Process.GetProcessesByName("CorelDRW");
            try { return runningProcesses.Length == 0; }
            finally { foreach (var process in runningProcesses) process.Dispose(); }
        }
    }

    private IReadOnlyList<string> InputExtensions => kind switch
    {
        CorelConversionKind.CdrToDxf => [".cdr"],
        CorelConversionKind.DxfToCdr or CorelConversionKind.DxfToSvg => [".dxf"],
        CorelConversionKind.SvgToDxf or CorelConversionKind.SvgToPdf => [".svg"],
        CorelConversionKind.PdfToSvg => [".pdf"],
        // PLT is intentionally omitted: the installed HPGL import filter can block a fresh hidden CorelDRAW instance.
        CorelConversionKind.ImportedVectorToSvg or CorelConversionKind.ImportedVectorToPdf => [".ai", ".cmx", ".wmf", ".emf"],
        _ => throw new ArgumentOutOfRangeException(),
    };
    private string OutputExtension => kind switch
    {
        CorelConversionKind.CdrToDxf or CorelConversionKind.SvgToDxf => ".dxf",
        CorelConversionKind.DxfToCdr => ".cdr",
        CorelConversionKind.DxfToSvg or CorelConversionKind.PdfToSvg => ".svg",
        CorelConversionKind.SvgToPdf or CorelConversionKind.ImportedVectorToPdf => ".pdf",
        CorelConversionKind.ImportedVectorToSvg => ".svg",
        _ => throw new ArgumentOutOfRangeException(),
    };

    public string DisplayName => $"{OutputExtension.TrimStart('.').ToUpperInvariant()} ({OutputExtension})";

    public bool CanConvert(IReadOnlyList<string> sourcePaths)
        => sourcePaths.Count > 0 && sourcePaths.All(path =>
            File.Exists(path) && InputExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));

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
                    throw new InvalidOperationException($"CorelDRAW did not create a valid {OutputExtension} file.");

                results.Add(new FileConversionResult(sourcePath, outputPath, null));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                results.Add(new FileConversionResult(sourcePath, null, error.Message));
            }
        }

        return results;
    }

    private string GetAvailableOutputPath(string sourcePath)
    {
        var candidate = Path.ChangeExtension(sourcePath, OutputExtension);
        if (!File.Exists(candidate))
            return candidate;

        var directory = Path.GetDirectoryName(sourcePath)!;
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        for (var index = 1; ; index++)
        {
            candidate = Path.Combine(directory, $"{name} ({index}){OutputExtension}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }
    private async Task ConvertFileAsync(string sourcePath, string outputPath, CancellationToken cancellationToken)
    {
        if (kind == CorelConversionKind.DxfToSvg)
        {
            await DxfSvgWriter.WriteAsync(sourcePath, outputPath, cancellationToken);
            return;
        }

        var svgPageSize = kind == CorelConversionKind.SvgToPdf ? SvgPageSize.ReadInMillimeters(sourcePath) : ((double WidthMm, double HeightMm)?)null;
        string? temporarySvgPath = null;
        try
        {
            var importPath = sourcePath;
            if (kind == CorelConversionKind.DxfToCdr)
            {
                temporarySvgPath = Path.Combine(Path.GetTempPath(), $"Consysto-DxfImport-{Guid.NewGuid():N}.svg");
                await DxfSvgWriter.WriteAsync(sourcePath, temporarySvgPath, cancellationToken);
                importPath = temporarySvgPath;
            }

            var svgPageWidthMm = svgPageSize?.WidthMm.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "0";
        var svgPageHeightMm = svgPageSize?.HeightMm.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "0";

        var operation = kind switch
            {
                CorelConversionKind.SvgToPdf => $$"""
                    document.Unit = 3
                    If Err.Number <> 0 Then Fail "Could not set millimeter units for the SVG page"
                    Set page = document.Pages(1)
                    If Err.Number <> 0 Then Fail "Could not access the imported SVG page"
                    Set shapes = page.Shapes.All
                    If Err.Number <> 0 Then Fail "Could not access imported SVG objects"
                    page.SetSize({{svgPageWidthMm}}, {{svgPageHeightMm}})
                    If Err.Number <> 0 Then Fail "Could not match the PDF page size to the SVG dimensions"
                    If page.Shapes.Count > 0 Then
                        moveX = page.SizeWidth / 2 - shapes.CenterX
                        moveY = page.SizeHeight / 2 - shapes.CenterY
                        shapes.Move moveX, moveY
                        If Err.Number <> 0 Then Fail "Could not center SVG objects on the resized page"
                    End If
                    document.PublishToPDF("{{EscapeVbScriptString(outputPath)}}")
                    If Err.Number <> 0 Then Fail "CorelDRAW failed to publish the vector PDF"
                    """,
                CorelConversionKind.ImportedVectorToSvg => $$"""
                    pageCount = document.Pages.Count
                    If Err.Number <> 0 Then Fail "Could not inspect imported vector pages"
                    If pageCount <> 1 Then Fail "The source contains multiple pages. Vector import currently exports one page only; no pages were silently discarded."
                    shapeCount = document.ActivePage.Shapes.Count
                    If Err.Number <> 0 Then Fail "Could not inspect imported vector objects"
                    If shapeCount = 0 Then Fail "CorelDRAW opened the file but imported no drawable objects. The source may be empty or unsupported."
                    Set exportFilter = document.ExportEx("{{EscapeVbScriptString(outputPath)}}", CLng({{SvgFilter}}), CLng(0), Nothing, Nothing)
                    If Err.Number <> 0 Then Fail "Could not initialize the SVG export filter"
                    If exportFilter Is Nothing Then Fail "CorelDRAW returned an empty SVG export filter"
                    exportFilter.Finish
                    If Err.Number <> 0 Then Fail "CorelDRAW failed while exporting SVG"
                    """,
                CorelConversionKind.ImportedVectorToPdf => $$"""
                    pageCount = document.Pages.Count
                    If Err.Number <> 0 Then Fail "Could not inspect imported vector pages"
                    If pageCount <> 1 Then Fail "The source contains multiple pages. Vector import currently exports one page only; no pages were silently discarded."
                    shapeCount = document.ActivePage.Shapes.Count
                    If Err.Number <> 0 Then Fail "Could not inspect imported vector objects"
                    If shapeCount = 0 Then Fail "CorelDRAW opened the file but imported no drawable objects. The source may be empty or unsupported."
                    document.PublishToPDF("{{EscapeVbScriptString(outputPath)}}")
                    If Err.Number <> 0 Then Fail "CorelDRAW failed to publish the vector PDF"
                    """,
                CorelConversionKind.PdfToSvg => $$"""
                    pageCount = document.Pages.Count
                    If Err.Number <> 0 Then Fail "Could not inspect PDF pages"
                    If pageCount <> 1 Then Fail "The PDF contains multiple pages. PDF-to-SVG currently exports one page only; no pages were silently discarded."
                    shapeCount = document.ActivePage.Shapes.Count
                    If Err.Number <> 0 Then Fail "Could not inspect imported PDF objects"
                    If shapeCount = 0 Then Fail "CorelDRAW opened the PDF but imported no drawable objects."
                    Set exportFilter = document.ExportEx("{{EscapeVbScriptString(outputPath)}}", CLng({{SvgFilter}}), CLng(0), Nothing, Nothing)
                    If Err.Number <> 0 Then Fail "Could not initialize the SVG export filter"
                    If exportFilter Is Nothing Then Fail "CorelDRAW returned an empty SVG export filter"
                    exportFilter.Finish
                    If Err.Number <> 0 Then Fail "CorelDRAW failed while exporting SVG"
                    """,
                CorelConversionKind.CdrToDxf or CorelConversionKind.SvgToDxf => $$"""
                    documentUnit = CLng(document.Unit)
                    If Err.Number <> 0 Then Fail "Could not read the document units"
                    dxfUnit = GetDxfUnit(documentUnit)
                    Set exportFilter = document.ExportEx("{{EscapeVbScriptString(outputPath)}}", CLng({{DxfFilter}}), CLng(0), Nothing, Nothing)
                    If Err.Number <> 0 Then Fail "Could not initialize the DXF export filter"
                    If exportFilter Is Nothing Then Fail "CorelDRAW returned an empty DXF export filter"
                    exportFilter.Units = CLng(dxfUnit)
                    If Err.Number <> 0 Then Fail "Could not set DXF output units"
                    exportFilter.Finish
                    If Err.Number <> 0 Then Fail "CorelDRAW failed while writing the DXF file"
                    """,
                CorelConversionKind.DxfToCdr => $$"""
                    Set saveOptions = corel.CreateStructSaveAsOptions()
                    If Err.Number <> 0 Then Fail "Could not create native CDR save options"
                    saveOptions.Filter = CLng(0)
                    saveOptions.Overwrite = False
                    saveOptions.Range = CLng(0)
                    document.SaveAs "{{EscapeVbScriptString(outputPath)}}", saveOptions
                    If Err.Number <> 0 Then Fail "Could not save the imported DXF geometry as a native CDR file"
                    """,
                _ => throw new ArgumentOutOfRangeException(),
            };

            var script = $$"""
                On Error Resume Next
                Dim corel, document, exportFilter, saveOptions, documentUnit, dxfUnit, page, shapes, moveX, moveY, pageCount, shapeCount
                Set corel = Nothing
                Set document = Nothing
                Set exportFilter = Nothing
                Set saveOptions = Nothing
                Set corel = CreateObject("CorelDRAW.Application")
                If Err.Number <> 0 Then Fail "Could not start CorelDRAW"
                corel.Visible = False
                If Err.Number <> 0 Then Fail "Could not configure CorelDRAW"

                Set document = corel.OpenDocument("{{EscapeVbScriptString(importPath)}}")
                If Err.Number <> 0 Then Fail "Could not open the source document in CorelDRAW"
                If document Is Nothing Then Fail "CorelDRAW returned an empty document"

                {{operation}}

                document.Close
                If Err.Number <> 0 Then Fail "Could not close the converted document"
                corel.Quit
                If Err.Number <> 0 Then Fail "Could not close CorelDRAW"
                WScript.Quit 0

                Function GetDxfUnit(documentUnit)
                    Select Case documentUnit
                        Case 1: GetDxfUnit = 0
                        Case 2: GetDxfUnit = 1
                        Case 3: GetDxfUnit = 3
                        Case 4: GetDxfUnit = 4
                        Case 6: GetDxfUnit = 2
                        Case 7: GetDxfUnit = 5
                        Case 8: GetDxfUnit = 6
                        Case 11: GetDxfUnit = 9
                        Case Else: Fail "Unsupported document units: " & CStr(documentUnit)
                    End Select
                End Function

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

            var timeoutMessage = $"CorelDRAW did not finish the {string.Join("/", InputExtensions)} to {OutputExtension} conversion within five minutes.";
            await VisualBasicComRunner.RunAsync(script, timeoutMessage, cancellationToken);
        }
        finally
        {
            if (temporarySvgPath is not null)
            {
                try { File.Delete(temporarySvgPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
    private static string EscapeVbScriptString(string value) => value.Replace("\"", "\"\"", StringComparison.Ordinal);
}

