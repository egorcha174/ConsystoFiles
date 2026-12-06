// Copyright (c) Consysto
// Licensed under the MIT License.

using Consysto.CadPreview;
using Consysto.CadPreview.Drawing;
using System.Globalization;
using System.IO;
using System.Text;

namespace Files.App.Services.Conversion;

/// <summary>Writes a clean, dimensioned SVG from the renderer-neutral geometry parsed by Files.</summary>
internal static class DxfSvgWriter
{
    public static Task WriteAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
        => Task.Run(() => Write(sourcePath, destinationPath, cancellationToken), cancellationToken);

    private static void Write(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        var drawing = CadPreviewSource.Load(sourcePath, cancellationToken).Drawing
            ?? throw new InvalidDataException("The DXF file could not be parsed as a 2D drawing.");
        if (drawing.Curves.Count == 0)
            throw new InvalidDataException("The DXF contains no supported line, arc, circle, or polyline geometry.");
        if (drawing.Bounds.IsEmpty || drawing.Bounds.Width <= 0 || drawing.Bounds.Height <= 0)
            throw new InvalidDataException("The DXF drawing has no measurable bounds.");

        var bounds = drawing.Bounds;
        var millimetersPerUnit = drawing.MillimetersPerUnit;
        var physicalWidth = millimetersPerUnit is { } widthUnit ? bounds.Width * widthUnit : bounds.Width;
        var physicalHeight = millimetersPerUnit is { } heightUnit ? bounds.Height * heightUnit : bounds.Height;
        var unit = millimetersPerUnit is null ? "px" : "mm";
        var strokeWidth = millimetersPerUnit is double mmPerUnit && mmPerUnit > 0
            ? 0.2 / mmPerUnit
            : Math.Max(bounds.Width, bounds.Height) / 1000;
        var transformY = bounds.MinY + bounds.MaxY;

        var colors = drawing.Primitives
            .OfType<PolylinePrimitive>()
            .GroupBy(primitive => primitive.Layer, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Color, StringComparer.OrdinalIgnoreCase);
        Rgb ColorFor(string layer)
        {
            if (!colors.TryGetValue(layer, out var color))
                return Rgb.Black;
            // ACI 7 is white in CAD's dark model space and black in its light model space.
            // SVG is normally displayed on white, so use black for this neutral layer color.
            return color.R > 245 && color.G > 245 && color.B > 245 ? Rgb.Black : color;
        }

        using var writer = new StreamWriter(destinationPath, false, new UTF8Encoding(false));
        writer.WriteLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        writer.WriteLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{Format(physicalWidth)}{unit}\" height=\"{Format(physicalHeight)}{unit}\" viewBox=\"{Format(bounds.MinX)} {Format(bounds.MinY)} {Format(bounds.Width)} {Format(bounds.Height)}\" preserveAspectRatio=\"xMidYMid meet\" shape-rendering=\"geometricPrecision\">");
        writer.WriteLine($"  <title>{EscapeXml(Path.GetFileName(sourcePath))}</title>");
        writer.WriteLine($"  <g transform=\"translate(0 {Format(transformY)}) scale(1 -1)\" fill=\"none\" stroke-linecap=\"round\" stroke-linejoin=\"round\">");

        foreach (var curve in drawing.Curves)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var color = ColorFor(curve.Layer);
            var stroke = $"rgb({color.R},{color.G},{color.B})";
            var layer = EscapeXml(curve.Layer);
            switch (curve.Shape)
            {
                case CurveShape.Line when curve.Points.Length >= 2:
                    writer.WriteLine($"    <path data-layer=\"{layer}\" d=\"M {Format(curve.Points[0].X)} {Format(curve.Points[0].Y)} L {Format(curve.Points[^1].X)} {Format(curve.Points[^1].Y)}\" stroke=\"{stroke}\" stroke-width=\"{Format(strokeWidth)}\" />");
                    break;

                case CurveShape.Arc when curve.Radius > 0 && curve.Closed:
                    writer.WriteLine($"    <circle data-layer=\"{layer}\" cx=\"{Format(curve.Center.X)}\" cy=\"{Format(curve.Center.Y)}\" r=\"{Format(curve.Radius)}\" stroke=\"{stroke}\" stroke-width=\"{Format(strokeWidth)}\" />");
                    break;

                case CurveShape.Arc when curve.Radius > 0 && curve.Points.Length >= 2:
                    var first = curve.Points[0];
                    var last = curve.Points[^1];
                    var startAngle = Math.Atan2(first.Y - curve.Center.Y, first.X - curve.Center.X);
                    var endAngle = Math.Atan2(last.Y - curve.Center.Y, last.X - curve.Center.X);
                    var sweep = endAngle - startAngle;
                    if (sweep < 0) sweep += 2 * Math.PI;
                    var largeArc = sweep > Math.PI ? 1 : 0;
                    writer.WriteLine($"    <path data-layer=\"{layer}\" d=\"M {Format(first.X)} {Format(first.Y)} A {Format(curve.Radius)} {Format(curve.Radius)} 0 {largeArc} 1 {Format(last.X)} {Format(last.Y)}\" stroke=\"{stroke}\" stroke-width=\"{Format(strokeWidth)}\" />");
                    break;

                case CurveShape.Curve when curve.Points.Length >= 2:
                    var path = new StringBuilder();
                    path.Append("M ").Append(Format(curve.Points[0].X)).Append(' ').Append(Format(curve.Points[0].Y));
                    for (var index = 1; index < curve.Points.Length; index++)
                        path.Append(" L ").Append(Format(curve.Points[index].X)).Append(' ').Append(Format(curve.Points[index].Y));
                    if (curve.Closed) path.Append(" Z");
                    writer.WriteLine($"    <path data-layer=\"{layer}\" d=\"{path}\" stroke=\"{stroke}\" stroke-width=\"{Format(strokeWidth)}\" />");
                    break;
            }
        }

        foreach (var text in drawing.Primitives.OfType<TextPrimitive>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(text.Value) || !double.IsFinite(text.Height) || text.Height <= 0)
                continue;
            var color = ColorFor(text.Layer);
            var fill = $"rgb({color.R},{color.G},{color.B})";
            var angle = -text.Rotation * 180 / Math.PI;
            var value = EscapeXml(text.Value).Replace("\r\n", "&#10;", StringComparison.Ordinal).Replace("\n", "&#10;", StringComparison.Ordinal);
            writer.WriteLine($"    <text data-layer=\"{EscapeXml(text.Layer)}\" transform=\"translate({Format(text.Position.X)} {Format(text.Position.Y)}) scale(1 -1) rotate({Format(angle)})\" font-size=\"{Format(text.Height)}\" fill=\"{fill}\" stroke=\"none\" xml:space=\"preserve\">{value}</text>");
        }

        writer.WriteLine("  </g>");
        writer.WriteLine("</svg>");
    }

    private static string Format(double value)
        => value.ToString("0.############", CultureInfo.InvariantCulture);

    private static string EscapeXml(string value)
        => value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
}
