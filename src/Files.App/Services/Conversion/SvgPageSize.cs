using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Files.App.Services.Conversion;

/// <summary>Reads an SVG viewport size and normalizes it to millimeters for CorelDRAW.</summary>
internal static class SvgPageSize
{
    private const double CssPixelsPerInch = 96d;
    private static readonly Regex LengthPattern = new(
        @"^\s*([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)\s*([a-zA-Z]*)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static (double WidthMm, double HeightMm) ReadInMillimeters(string path)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
        };

        using var reader = XmlReader.Create(path, settings);
        var root = XDocument.Load(reader).Root
            ?? throw new InvalidDataException("The SVG document has no root element.");
        if (!string.Equals(root.Name.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The source XML is not an SVG document.");

        var viewBox = ParseViewBox((string?)root.Attribute("viewBox"));
        var width = ParseLength((string?)root.Attribute("width"));
        var height = ParseLength((string?)root.Attribute("height"));

        if (width is null && height is null)
        {
            if (viewBox is { } box)
                return (PixelsToMillimeters(box.Width), PixelsToMillimeters(box.Height));

            // SVG's default replaced-element viewport is 300 by 150 CSS pixels.
            return (PixelsToMillimeters(300), PixelsToMillimeters(150));
        }

        if (width is null && viewBox is { } widthBox)
            width = height!.Value * widthBox.Width / widthBox.Height;
        if (height is null && viewBox is { } heightBox)
            height = width!.Value * heightBox.Height / heightBox.Width;

        if (width is null || height is null)
            throw new InvalidDataException("The SVG page size cannot be determined from its width, height, and viewBox.");
        if (width <= 0 || height <= 0 || !double.IsFinite(width.Value) || !double.IsFinite(height.Value))
            throw new InvalidDataException("The SVG page dimensions must be finite positive values.");

        return (width.Value, height.Value);
    }

    private static (double Width, double Height)? ParseViewBox(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var parts = Regex.Split(value.Trim(), @"[\s,]+");
        if (parts.Length != 4
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var width)
            || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var height)
            || width <= 0 || height <= 0)
            return null;

        return (width, height);
    }

    private static double? ParseLength(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var match = LengthPattern.Match(value);
        if (!match.Success
            || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number))
            return null;

        var millimeters = match.Groups[2].Value.ToLowerInvariant() switch
        {
            "" or "px" => PixelsToMillimeters(number),
            "mm" => number,
            "cm" => number * 10d,
            "in" => number * 25.4d,
            "pt" => number * 25.4d / 72d,
            "pc" => number * 25.4d / 6d,
            "q" => number * 0.25d,
            _ => double.NaN,
        };

        return double.IsFinite(millimeters) && millimeters > 0 ? millimeters : null;
    }

    private static double PixelsToMillimeters(double pixels) => pixels * 25.4d / CssPixelsPerInch;
}
