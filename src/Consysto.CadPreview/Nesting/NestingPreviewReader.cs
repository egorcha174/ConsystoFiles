using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Consysto.CadPreview.Drawing;

namespace Consysto.CadPreview.Nesting;

/// <summary>Reads nesting projects into the shared 2D preview model without depending on Consysto Nesting.</summary>
public static class NestingPreviewReader
{
    private const int MaxCnestBytes = 4 * 1024 * 1024;
    private const int MaxProjectBytes = 24 * 1024 * 1024;
    private const int MaxSources = 500;
    private const int MaxSheets = 10_000;
    private const int MaxPlacements = 10_000;
    private const int MaxShownSheets = 25;
    private const int MaxNspContours = 100_000;
    private const int MaxNspPoints = 500_000;
    private const double Epsilon = 1e-7;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, MaxDepth = 48 };
    private static readonly Rgb CutColor = new(43, 52, 64);
    private static readonly Rgb EngraveColor = new(14, 116, 144);
    private static readonly Rgb BendColor = new(180, 110, 45);
    private static readonly Rgb SheetColor = new(145, 145, 145);
    private static readonly Rgb LabelColor = new(95, 105, 115);

    private sealed record ProjectDocument(int Version, ProjectOptions Options, List<ProjectSource> Sources, List<ProjectSheet> Sheets);
    private sealed record ProjectOptions(double SheetWidthMm, double SheetHeightMm, double GapMm, double MarginMm);
    private sealed record ProjectSource(string RelativePath, string Sha256, int Quantity, string? Material,
        double ThicknessMm, Dictionary<string, string> LayerMap, string? EmbeddedName = null,
        List<EmbeddedElement>? EmbeddedElements = null, bool UsedSoftImport = false);
    private sealed record EmbeddedElement(string Kind, string Layer, double X, double Y, double X2 = 0, double Y2 = 0,
        double Radius = 0, double StartDegrees = 0, double SweepDegrees = 0);
    private sealed record ProjectSheet(int Index, List<ProjectPlacement> Placements, List<ProjectGraphic>? Graphics = null,
        double ThicknessMm = 0, string? Material = null, ProjectOptions? Options = null);
    private sealed record ProjectPlacement(int SourceIndex, int Instance, double X, double Y, double Angle, bool Mirrored = false);
    private sealed record ProjectGraphic(string Layer, string Kind, double X1, double Y1, double X2, double Y2,
        string? Text = null, double CornerRadius = 0, double ArcSweepDegrees = 0);
    private sealed record SourcePath(Point2[] Points, bool Closed, string Layer, bool IsCut);
    private sealed record SourceCurve(CurveShape Shape, Point2[] Points, bool Closed, Point2 Center, double Radius, double Length, string Layer);
    private sealed record SourceGeometry(IReadOnlyList<SourcePath> Paths, Bounds2 CutBounds, IReadOnlyList<SourceCurve> Curves);
    private readonly record struct RawPoint(double X, double Y, double Bulge);

    public static bool IsSupported(string? extension)
        => extension is not null && (extension.Equals(".cnest", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".nsp", StringComparison.OrdinalIgnoreCase));

    public static Drawing2D Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cnest" => LoadCnest(path),
            ".nsp" => LoadNsp(path),
            _ => throw new NotSupportedException($"Unsupported nesting preview format: {Path.GetExtension(path)}"),
        };
    }

    /// <summary>Includes referenced DXF identities in the thumbnail cache key.</summary>
    public static string GetDependencyCacheIdentity(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > MaxCnestBytes) return string.Empty;
            using var json = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 48 });
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("Sources", out var sources)
                || sources.ValueKind != JsonValueKind.Array)
                return string.Empty;
            string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var value = new StringBuilder();
            foreach (var source in sources.EnumerateArray())
            {
                if (source.ValueKind != JsonValueKind.Object
                    || !source.TryGetProperty("RelativePath", out var relative)
                    || relative.ValueKind != JsonValueKind.String) continue;
                string? relativePath = relative.GetString();
                if (string.IsNullOrWhiteSpace(relativePath) || relativePath.StartsWith("embedded://", StringComparison.OrdinalIgnoreCase)) continue;
                string full = Path.GetFullPath(Path.Combine(folder, relativePath));
                try
                {
                    var dependency = new FileInfo(full);
                    value.Append(full).Append('|');
                    value.Append(dependency.Exists ? $"{dependency.Length}|{dependency.LastWriteTimeUtc.Ticks}" : "missing").Append('\n');
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { value.Append(relativePath).Append("|unavailable\n"); }
            }
            return value.Length == 0 ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString())));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return "unavailable"; }
    }

    private static Drawing2D LoadCnest(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Consysto Nesting project was not found.", path);
        if (info.Length is <= 0 or > MaxCnestBytes) throw new InvalidDataException("The .cnest project is empty or exceeds the 4 MB preview limit.");
        ProjectDocument project;
        try
        {
            project = JsonSerializer.Deserialize<ProjectDocument>(File.ReadAllBytes(path), JsonOptions)
                ?? throw new InvalidDataException("The .cnest project is empty.");
        }
        catch (JsonException ex) { throw new InvalidDataException("The .cnest project contains invalid JSON.", ex); }
        if (project.Version != 1 || project.Options is null || project.Sources is null || project.Sheets is null
            || project.Sources.Count > MaxSources || project.Sheets.Count > MaxSheets)
            throw new InvalidDataException("The .cnest project has an unsupported version or invalid structure.");

        if (project.Sheets.Count == 0)
        {
            double width = PositiveDimension(project.Options.SheetWidthMm, "sheet width");
            double height = PositiveDimension(project.Options.SheetHeightMm, "sheet height");
            var draft = NewDrawing(path, "Consysto Nesting");
            AddSheetFrame(draft, 0, 0, width, height);
            AddLabel(draft, 12, height + 12, "Consysto Nesting · раскладка ещё не сохранена");
            draft.Notes.Add("This project has no saved sheet placements yet.");
            draft.RecalculateBounds();
            return draft;
        }
        int total = 0;
        foreach (var sheet in project.Sheets)
        {
            if (sheet?.Placements is null) throw new InvalidDataException("The .cnest project contains an invalid sheet.");
            total = checked(total + sheet.Placements.Count);
            if (total > MaxPlacements) throw new InvalidDataException("The .cnest project contains more than 10,000 placements.");
        }

        int shown = Math.Min(project.Sheets.Count, MaxShownSheets);
        var sheetSizes = new (double Width, double Height)[shown];
        double cellWidth = 1, cellHeight = 1;
        for (int i = 0; i < shown; i++)
        {
            var options = project.Sheets[i].Options ?? project.Options;
            double w = PositiveDimension(options.SheetWidthMm, "sheet width");
            double h = PositiveDimension(options.SheetHeightMm, "sheet height");
            sheetSizes[i] = (w, h);
            cellWidth = Math.Max(cellWidth, w);
            cellHeight = Math.Max(cellHeight, h);
        }

        int columns = Math.Min(5, (int)Math.Ceiling(Math.Sqrt(shown)));
        const double cellGap = 120;
        const double labelHeight = 34;
        var drawing = NewDrawing(path, "Consysto Nesting");
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var sourceCache = new Dictionary<int, SourceGeometry?>();
        var sourceErrors = new HashSet<int>();
        for (int sheetIndex = 0; sheetIndex < shown; sheetIndex++)
        {
            var sheet = project.Sheets[sheetIndex];
            var (width, height) = sheetSizes[sheetIndex];
            double offsetX = (sheetIndex % columns) * (cellWidth + cellGap);
            double offsetY = (sheetIndex / columns) * (cellHeight + cellGap + labelHeight);
            AddSheetFrame(drawing, offsetX, offsetY, width, height);
            AddLabel(drawing, offsetX, offsetY + height + 12,
                $"Лист {sheetIndex + 1} · {width:0.#}×{height:0.#} мм · {sheet.Placements.Count} дет.");

            foreach (var placement in sheet.Placements)
            {
                if (!IsFinite(placement.X, placement.Y, placement.Angle)
                    || placement.SourceIndex < 0 || placement.SourceIndex >= project.Sources.Count)
                { drawing.Notes.Add($"Sheet {sheetIndex + 1}: skipped an invalid placement."); continue; }

                int sourceIndex = placement.SourceIndex;
                if (!sourceCache.TryGetValue(sourceIndex, out var geometry))
                {
                    try { geometry = LoadSourceGeometry(project.Sources[sourceIndex], folder); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                        or JsonException or ArgumentException or NotSupportedException)
                    {
                        geometry = null;
                        if (sourceErrors.Add(sourceIndex))
                            drawing.Notes.Add($"Source {Path.GetFileName(project.Sources[sourceIndex].RelativePath)}: {ex.Message}");
                    }
                    sourceCache[sourceIndex] = geometry;
                }
                if (geometry is null || geometry.Paths.Count == 0 || geometry.CutBounds.IsEmpty) continue;
                AddPlacedGeometry(drawing, geometry, placement, offsetX, offsetY);
            }
            if (sheet.Graphics is { Count: > 0 })
                foreach (var graphic in sheet.Graphics) AddSheetGraphic(drawing, graphic, offsetX, offsetY);
        }
        if (project.Sheets.Count > shown) drawing.Notes.Add($"Preview shows the first {shown} of {project.Sheets.Count} sheets.");
        drawing.RecalculateBounds();
        return drawing;
    }

    private static SourceGeometry LoadSourceGeometry(ProjectSource source, string folder)
    {
        if (string.IsNullOrWhiteSpace(source.RelativePath) || source.LayerMap is null)
            throw new InvalidDataException("The source reference is incomplete.");
        if (source.RelativePath.StartsWith("embedded://", StringComparison.OrdinalIgnoreCase))
        {
            if (source.EmbeddedElements is null || source.EmbeddedElements.Count == 0)
                throw new InvalidDataException("Embedded geometry is missing.");
            var paths = source.EmbeddedElements.Select(ToPath).Where(p => p is not null).Cast<SourcePath>().ToArray();
            var embeddedCurves = source.EmbeddedElements.Select(ToCurve).Where(c => c is not null).Cast<SourceCurve>().ToArray();
            return CreateGeometry(paths, embeddedCurves);
        }

        string sourcePath = Path.GetFullPath(Path.Combine(folder, source.RelativePath));
        var info = new FileInfo(sourcePath);
        if (!info.Exists) throw new FileNotFoundException("Referenced DXF was not found.", sourcePath);
        if (info.Length is <= 0 or > MaxProjectBytes) throw new InvalidDataException("The referenced DXF exceeds the 24 MB preview limit.");
        if (string.IsNullOrWhiteSpace(source.Sha256) || !source.Sha256.Equals("EMBEDDED", StringComparison.OrdinalIgnoreCase))
        {
            using var input = File.OpenRead(sourcePath);
            string hash = Convert.ToHexString(SHA256.HashData(input));
            if (!hash.Equals(source.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The referenced DXF has changed since the project was saved.");
        }

        var sourceDrawing = CadDrawingLoader.Load(sourcePath);
        double unitScale = source.UsedSoftImport ? ResolveSoftImportScale(sourcePath, sourceDrawing) : 1.0;
        var result = new List<SourcePath>();
        var curves = new List<SourceCurve>();
        foreach (var primitive in sourceDrawing.Primitives.OfType<PolylinePrimitive>())
        {
            string? layer = MappedLayer(source.LayerMap, primitive.Layer);
            if (layer is null) continue;
            if (primitive.Points.Length < 2) continue;
            var points = unitScale == 1 ? primitive.Points : primitive.Points.Select(p => new Point2(p.X * unitScale, p.Y * unitScale)).ToArray();
            result.Add(new SourcePath(points, primitive.Closed, layer, layer == "CUT"));
        }
        foreach (var curve in sourceDrawing.Curves)
        {
            string? layer = MappedLayer(source.LayerMap, curve.Layer);
            if (layer is null) continue;
            curves.Add(new SourceCurve(curve.Shape,
                unitScale == 1 ? curve.Points : curve.Points.Select(p => new Point2(p.X * unitScale, p.Y * unitScale)).ToArray(),
                curve.Closed, new Point2(curve.Center.X * unitScale, curve.Center.Y * unitScale),
                curve.Radius * unitScale, curve.Length * unitScale, layer));
        }
        return CreateGeometry(result, curves);
    }

    private static SourcePath? ToPath(EmbeddedElement element)
    {
        string? layer = MapOperation(element.Layer);
        if (layer is null) return null;
        var points = element.Kind.ToLowerInvariant() switch
        {
            "line" => new[] { new Point2(element.X, element.Y), new Point2(element.X2, element.Y2) },
            "circle" when element.Radius > Epsilon => SampleCircle(element.X, element.Y, element.Radius, 72),
            "arc" when element.Radius > Epsilon && Math.Abs(element.SweepDegrees) > Epsilon
                => SampleArc(element.X, element.Y, element.Radius, element.StartDegrees, element.SweepDegrees),
            _ => Array.Empty<Point2>(),
        };
        if (points.Length < 2 || points.Any(p => !IsFinite(p.X, p.Y))) return null;
        return new SourcePath(points, element.Kind.Equals("circle", StringComparison.OrdinalIgnoreCase), layer, layer == "CUT");
    }

    private static SourceCurve? ToCurve(EmbeddedElement element)
    {
        string? layer = MapOperation(element.Layer);
        if (layer is null) return null;
        if (element.Kind.Equals("line", StringComparison.OrdinalIgnoreCase))
        {
            var a = new Point2(element.X, element.Y);
            var b = new Point2(element.X2, element.Y2);
            return new SourceCurve(CurveShape.Line, [a, b], false, default, 0, Distance(a, b), layer);
        }
        if (element.Kind.Equals("circle", StringComparison.OrdinalIgnoreCase) && element.Radius > Epsilon)
        {
            var points = SampleCircle(element.X, element.Y, element.Radius, 72)[..^1];
            return new SourceCurve(CurveShape.Arc, points, true, new Point2(element.X, element.Y),
                element.Radius, 2 * Math.PI * element.Radius, layer);
        }
        if (element.Kind.Equals("arc", StringComparison.OrdinalIgnoreCase)
            && element.Radius > Epsilon && Math.Abs(element.SweepDegrees) > Epsilon)
        {
            var points = SampleArc(element.X, element.Y, element.Radius, element.StartDegrees, element.SweepDegrees);
            return new SourceCurve(CurveShape.Arc, points, false, new Point2(element.X, element.Y),
                element.Radius, element.Radius * Math.Abs(element.SweepDegrees) * Math.PI / 180, layer);
        }
        return null;
    }

    private static SourceGeometry CreateGeometry(IReadOnlyList<SourcePath> paths, IReadOnlyList<SourceCurve> curves)
    {
        var bounds = Bounds2.Empty;
        foreach (var path in paths.Where(p => p.IsCut))
            foreach (var point in path.Points) bounds.Include(point);
        foreach (var curve in curves.Where(c => c.Layer == "CUT"))
            foreach (var point in CurveBoundsPoints(curve)) bounds.Include(point);
        return new SourceGeometry(paths, bounds, curves);
    }

    private static void AddPlacedGeometry(Drawing2D drawing, SourceGeometry source, ProjectPlacement placement,
        double sheetOffsetX, double sheetOffsetY)
    {
        double radians = placement.Angle * Math.PI / 180.0;
        double cos = Math.Cos(radians), sin = Math.Sin(radians);
        Point2 Transform(Point2 p)
        {
            double x = placement.Mirrored ? -p.X : p.X;
            return new Point2(x * cos - p.Y * sin, x * sin + p.Y * cos);
        }
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        void Include(Point2 point)
        {
            var q = Transform(point);
            minX = Math.Min(minX, q.X);
            minY = Math.Min(minY, q.Y);
        }
        foreach (var path in source.Paths.Where(p => p.IsCut))
            foreach (var p in path.Points) Include(p);
        foreach (var curve in source.Curves.Where(c => c.Layer == "CUT"))
            foreach (var p in CurveBoundsPoints(curve)) Include(p);
        if (!double.IsFinite(minX) || !double.IsFinite(minY)) return;
        double dx = placement.X - minX + sheetOffsetX;
        double dy = placement.Y - minY + sheetOffsetY;
        foreach (var path in source.Paths)
        {
            var points = path.Points.Select(p =>
            {
                var q = Transform(p);
                return new Point2(q.X + dx, q.Y + dy);
            }).ToArray();
            drawing.Primitives.Add(new PolylinePrimitive(ColorFor(path.Layer), path.Layer, points, path.Closed));
            drawing.Layers.Add(path.Layer);
        }
        foreach (var curve in source.Curves.Where(c => c.Layer == "CUT"))
        {
            var points = curve.Points.Select(p =>
            {
                var q = Transform(p);
                return new Point2(q.X + dx, q.Y + dy);
            }).ToArray();
            var center = Transform(curve.Center);
            drawing.Curves.Add(new DrawingCurve
            {
                Shape = curve.Shape,
                Points = points,
                Closed = curve.Closed,
                Center = new Point2(center.X + dx, center.Y + dy),
                Radius = curve.Radius,
                Length = curve.Length,
                Layer = curve.Layer,
            });
        }
    }
    private static Drawing2D LoadNsp(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("RayTools project was not found.", path);
        if (info.Length is <= 0 or > MaxProjectBytes) throw new InvalidDataException("The .nsp project is empty or exceeds the 24 MB preview limit.");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxProjectBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        XDocument document;
        using (var stream = File.OpenRead(path))
        using (var reader = XmlReader.Create(stream, settings))
            document = XDocument.Load(reader, LoadOptions.None);
        var root = document.Root ?? throw new InvalidDataException("The .nsp project has no XML root element.");
        var nodes = root.Descendants().Where(e => e.Name.LocalName == "PolylineNode").Take(MaxNspContours + 1).ToList();
        if (nodes.Count == 0) throw new InvalidDataException("No PolylineNode contours were found in the .nsp project.");
        if (nodes.Count > MaxNspContours) throw new InvalidDataException("The .nsp project contains too many contours for preview.");

        int totalPoints = 0;
        var contours = new List<SourcePath>(nodes.Count);
        var curves = new List<SourceCurve>();
        var bounds = Bounds2.Empty;
        foreach (var node in nodes)
        {
            var common = node.Elements().FirstOrDefault(e => e.Name.LocalName == "CommonProperty");
            string tlayer = (Attribute(common, "tlayer") ?? "1").Trim();
            string tlayerb = (Attribute(common, "tlayerb") ?? string.Empty).Trim();
            string layer = tlayerb.Equals("ENGRAVE", StringComparison.OrdinalIgnoreCase) || tlayer == "8" ? "ENGRAVE" : "CUT";
            var list = node.Elements().FirstOrDefault(e => e.Name.LocalName == "pListAndBulges");
            if (list is null) continue;
            var raw = new List<RawPoint>();
            foreach (var element in list.Elements().Where(e => e.Name.LocalName == "endNode"))
            {
                if (++totalPoints > MaxNspPoints) throw new InvalidDataException("The .nsp project contains too many contour points for preview.");
                double x = ParseDouble(Attribute(element, "x"), double.NaN);
                double y = ParseDouble(Attribute(element, "y"), double.NaN);
                double bulge = ParseDouble(Attribute(element, "bul"), 0);
                if (double.IsFinite(x) && double.IsFinite(y)) raw.Add(new RawPoint(x, y, double.IsFinite(bulge) ? bulge : 0));
            }
            if (raw.Count < 2) continue;
            bool closed = raw.Count >= 3 && Distance(raw[0].X, raw[0].Y, raw[^1].X, raw[^1].Y) <= 0.05;
            var points = DecodePolyline(raw, closed, layer, out var decodedCurves);
            curves.AddRange(decodedCurves);
            if (points.Length < 2) continue;
            contours.Add(new SourcePath(points, closed, layer, layer == "CUT"));
            foreach (var point in points) bounds.Include(point);
            foreach (var curve in decodedCurves)
                foreach (var point in CurveBoundsPoints(curve)) bounds.Include(point);
        }
        if (contours.Count == 0 || bounds.IsEmpty) throw new InvalidDataException("No supported contours could be decoded from the .nsp project.");

        double shiftX = 0, shiftY = 0;
        if (bounds.MinX < 0 || bounds.MinY < 0)
        {
            shiftX = 10 - bounds.MinX;
            shiftY = 10 - bounds.MinY;
        }
        double maxX = bounds.MaxX + shiftX, maxY = bounds.MaxY + shiftY;
        double sheetWidth = 3000, sheetHeight = 1500;
        const double margin = 10;
        if (maxX > sheetWidth - margin) sheetWidth = Math.Ceiling((maxX + margin) / 100) * 100;
        if (maxY > sheetHeight - margin) sheetHeight = Math.Ceiling((maxY + margin) / 100) * 100;

        var drawing = NewDrawing(path, "RayTools NSP");
        AddSheetFrame(drawing, 0, 0, sheetWidth, sheetHeight);
        foreach (var contour in contours)
        {
            var points = contour.Points.Select(p => new Point2(p.X + shiftX, p.Y + shiftY)).ToArray();
            drawing.Primitives.Add(new PolylinePrimitive(ColorFor(contour.Layer), contour.Layer, points, contour.Closed));
            drawing.Layers.Add(contour.Layer);

        }
        foreach (var curve in curves.Where(c => c.Layer == "CUT"))
        {
            var points = curve.Points.Select(p => new Point2(p.X + shiftX, p.Y + shiftY)).ToArray();
            drawing.Curves.Add(new DrawingCurve
            {
                Shape = curve.Shape,
                Points = points,
                Closed = curve.Closed,
                Center = new Point2(curve.Center.X + shiftX, curve.Center.Y + shiftY),
                Radius = curve.Radius,
                Length = curve.Length,
                Layer = curve.Layer,
            });
        }
        double thickness = ParseDouble(Attribute(root, "NormalThickness"), 0);
        string material = Attribute(root, "NormalMaterial")?.Trim() ?? string.Empty;
        if (thickness > 0 || !string.IsNullOrWhiteSpace(material))
            AddLabel(drawing, 14, sheetHeight + 24, $"RayTools · {material}{(thickness > 0 ? $" · {thickness:0.###} мм" : string.Empty)}");
        drawing.RecalculateBounds();
        return drawing;
    }

    private static Point2[] DecodePolyline(IReadOnlyList<RawPoint> points, bool closed, string layer, out List<SourceCurve> curves)
    {
        curves = [];
        if (points.Count == 3 && closed
            && Math.Abs(Math.Abs(points[0].Bulge) - 1) < 1e-4
            && Math.Abs(Math.Abs(points[1].Bulge) - 1) < 1e-4
            && Math.Sign(points[0].Bulge) == Math.Sign(points[1].Bulge))
        {
            double cx = (points[0].X + points[1].X) * 0.5;
            double cy = (points[0].Y + points[1].Y) * 0.5;
            double radius = Distance(points[0].X, points[0].Y, points[1].X, points[1].Y) * 0.5;
            if (radius > Epsilon)
            {
                var circle = SampleCircle(cx, cy, radius, 72);
                curves.Add(new SourceCurve(CurveShape.Arc, circle[..^1], true, new Point2(cx, cy),
                    radius, 2 * Math.PI * radius, layer));
                return circle;
            }
        }

        var result = new List<Point2>(points.Count * 2) { new(points[0].X, points[0].Y) };
        for (int i = 0; i < points.Count - 1; i++)
        {
            var a = points[i]; var b = points[i + 1];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double chord = Math.Sqrt(dx * dx + dy * dy);
            if (chord <= Epsilon) continue;
            var startPoint = new Point2(a.X, a.Y);
            var endPoint = new Point2(b.X, b.Y);
            if (Math.Abs(a.Bulge) < 1e-6)
            {
                result.Add(endPoint);
                curves.Add(new SourceCurve(CurveShape.Line, [startPoint, endPoint], false, default, 0, chord, layer));
                continue;
            }

            double sweep = 4 * Math.Atan(a.Bulge);
            double sinHalf = Math.Sin(sweep * 0.5);
            if (Math.Abs(sinHalf) < 1e-7)
            {
                result.Add(endPoint);
                curves.Add(new SourceCurve(CurveShape.Line, [startPoint, endPoint], false, default, 0, chord, layer));
                continue;
            }
            double radius = chord / (2 * Math.Abs(sinHalf));
            double h = (chord * 0.5) / Math.Tan(sweep * 0.5);
            double mx = (a.X + b.X) * 0.5, my = (a.Y + b.Y) * 0.5;
            double cx = mx - dy / chord * h, cy = my + dx / chord * h;
            double start = Math.Atan2(a.Y - cy, a.X - cx);
            var arcPoints = SampleArc(cx, cy, radius, start * 180 / Math.PI, sweep * 180 / Math.PI);
            result.AddRange(arcPoints.Skip(1));
            curves.Add(new SourceCurve(CurveShape.Arc, arcPoints, false, new Point2(cx, cy),
                radius, radius * Math.Abs(sweep), layer));
        }
        return result.ToArray();
    }
    private static Point2[] SampleCircle(double cx, double cy, double radius, int steps)
    {
        var points = new Point2[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            double angle = 2 * Math.PI * i / steps;
            points[i] = new Point2(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
        }
        return points;
    }

    private static Point2[] SampleArc(double cx, double cy, double radius, double startDegrees, double sweepDegrees)
    {
        int steps = Math.Clamp((int)Math.Ceiling(Math.Abs(sweepDegrees) / 7.5), 2, 96);
        var points = new Point2[steps + 1];
        double start = startDegrees * Math.PI / 180, sweep = sweepDegrees * Math.PI / 180;
        for (int i = 0; i <= steps; i++)
        {
            double angle = start + sweep * i / steps;
            points[i] = new Point2(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
        }
        return points;
    }
    private static Point2[] RoundedRectangle(ProjectGraphic graphic, double offsetX, double offsetY)
    {
        double x = graphic.X1, y = graphic.Y1, width = graphic.X2, height = graphic.Y2;
        double radius = Math.Clamp(graphic.CornerRadius, 0, Math.Min(width, height) * 0.499);
        Point2 P(double px, double py) => new(px + offsetX, py + offsetY);
        if (radius <= Epsilon)
            return [P(x, y), P(x + width, y), P(x + width, y + height), P(x, y + height), P(x, y)];

        var points = new List<Point2> { P(x + radius, y), P(x + width - radius, y) };
        void AddArc(double cx, double cy, double start)
        {
            var arc = SampleArc(cx, cy, radius, start, 90);
            points.AddRange(arc.Skip(1).Select(p => P(p.X, p.Y)));
        }

        AddArc(x + width - radius, y + radius, 270);
        points.Add(P(x + width, y + height - radius));
        AddArc(x + width - radius, y + height - radius, 0);
        points.Add(P(x + radius, y + height));
        AddArc(x + radius, y + height - radius, 90);
        points.Add(P(x, y + radius));
        AddArc(x + radius, y + radius, 180);
        points.Add(points[0]);
        return points.ToArray();
    }
    private static void AddSheetGraphic(Drawing2D drawing, ProjectGraphic graphic, double offsetX, double offsetY)
    {
        string? layer = MapOperation(graphic.Layer);
        if (layer is null || !IsFinite(graphic.X1, graphic.Y1, graphic.X2, graphic.Y2, graphic.CornerRadius, graphic.ArcSweepDegrees)) return;
        Point2 P(double x, double y) => new(x + offsetX, y + offsetY);
        var points = graphic.Kind.ToLowerInvariant() switch
        {
            "line" => new[] { P(graphic.X1, graphic.Y1), P(graphic.X2, graphic.Y2) },
            "rectangle" when graphic.X2 > 0 && graphic.Y2 > 0 => RoundedRectangle(graphic, offsetX, offsetY),
            "circle" when graphic.X2 > 0 => SampleCircle(graphic.X1 + offsetX, graphic.Y1 + offsetY, graphic.X2, 48),
            "arc" when graphic.X2 > 0 && Math.Abs(graphic.ArcSweepDegrees) > Epsilon =>
                SampleArc(graphic.X1 + offsetX, graphic.Y1 + offsetY, graphic.X2, graphic.Y2, graphic.ArcSweepDegrees),
            _ => Array.Empty<Point2>(),
        };
        if (points.Length > 1)
        {
            drawing.Primitives.Add(new PolylinePrimitive(ColorFor(layer), layer, points,
                graphic.Kind.Equals("rectangle", StringComparison.OrdinalIgnoreCase)
                || graphic.Kind.Equals("circle", StringComparison.OrdinalIgnoreCase)));
            drawing.Layers.Add(layer);
        }
        if (graphic.Kind.Equals("text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(graphic.Text)
            && graphic.X2 > 0)
        {
            drawing.Primitives.Add(new TextPrimitive(ColorFor(layer), layer, P(graphic.X1, graphic.Y1), graphic.X2,
                graphic.Y2 * Math.PI / 180, graphic.Text));
            drawing.Layers.Add(layer);
        }
    }

    private static Drawing2D NewDrawing(string path, string version) => new()
    {
        SourcePath = path,
        Version = version,
        Space = "Sheet layout",
        MillimetersPerUnit = 1,
    };

    private static void AddSheetFrame(Drawing2D drawing, double x, double y, double width, double height)
    {
        var points = new[]
        {
            new Point2(x, y), new Point2(x + width, y), new Point2(x + width, y + height),
            new Point2(x, y + height), new Point2(x, y),
        };
        drawing.Primitives.Add(new PolylinePrimitive(SheetColor, "SHEET", points, true));
        drawing.Layers.Add("SHEET");
    }

    private static void AddLabel(Drawing2D drawing, double x, double y, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            drawing.Primitives.Add(new TextPrimitive(LabelColor, "LABEL", new Point2(x, y), 18, 0, value));
            drawing.Layers.Add("LABEL");
        }
    }

    private static IEnumerable<Point2> CurveBoundsPoints(SourceCurve curve)
    {
        foreach (var point in curve.Points) yield return point;
        if (curve.Shape != CurveShape.Arc || curve.Radius <= Epsilon || curve.Points.Length < 2) yield break;
        double[] cardinal = [0, Math.PI / 2, Math.PI, Math.PI * 1.5];
        if (curve.Closed)
        {
            foreach (double angle in cardinal)
                yield return new Point2(curve.Center.X + curve.Radius * Math.Cos(angle),
                    curve.Center.Y + curve.Radius * Math.Sin(angle));
            yield break;
        }
        double start = Math.Atan2(curve.Points[0].Y - curve.Center.Y, curve.Points[0].X - curve.Center.X);
        double sweep = 0;
        for (int i = 1; i < curve.Points.Length; i++)
        {
            double previous = Math.Atan2(curve.Points[i - 1].Y - curve.Center.Y, curve.Points[i - 1].X - curve.Center.X);
            double current = Math.Atan2(curve.Points[i].Y - curve.Center.Y, curve.Points[i].X - curve.Center.X);
            sweep += Math.Atan2(Math.Sin(current - previous), Math.Cos(current - previous));
        }
        foreach (double angle in cardinal)
        {
            double distance = sweep >= 0 ? NormalizePositive(angle - start) : NormalizePositive(start - angle);
            if (distance <= Math.Abs(sweep) + 1e-8)
                yield return new Point2(curve.Center.X + curve.Radius * Math.Cos(angle),
                    curve.Center.Y + curve.Radius * Math.Sin(angle));
        }
    }

    private static double ResolveSoftImportScale(string path, Drawing2D drawing)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[(int)Math.Min(stream.Length, 262_144)];
        int read = stream.Read(buffer, 0, buffer.Length);
        string header = Encoding.Latin1.GetString(buffer, 0, read);
        var match = Regex.Match(header, @"(?m)^\s*9\s*\r?\n\s*\$INSUNITS\s*\r?\n\s*70\s*\r?\n\s*(-?\d+)\s*(?:\r?\n|$)");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int units))
            return 1;
        double rawMax = Math.Max(drawing.Bounds.Width, drawing.Bounds.Height);
        return units switch
        {
            1 when rawMax * 25.4 <= 25_000 => 25.4,
            2 when rawMax * 304.8 <= 25_000 => 304.8,
            5 when rawMax * 10 <= 25_000 => 10,
            6 when rawMax < 25 && rawMax * 1000 <= 25_000 => 1000,
            _ => 1,
        };
    }
    private static double NormalizePositive(double radians)
    {
        double turn = Math.PI * 2;
        radians %= turn;
        return radians < 0 ? radians + turn : radians;
    }
    private static string? MappedLayer(IReadOnlyDictionary<string, string> layerMap, string sourceLayer)
    {
        foreach (var entry in layerMap)
            if (entry.Key.Equals(sourceLayer, StringComparison.OrdinalIgnoreCase))
                return MapOperation(entry.Value);
        return null;
    }

    private static string? MapOperation(string? operation)
    {
        if (string.IsNullOrWhiteSpace(operation)) return null;
        return operation.Trim().ToLowerInvariant() switch
        {
            "cut" or "резка" => "CUT",
            "engrave" or "mark" or "гравировка" => "ENGRAVE",
            "bend" or "гиб" => "BEND",
            _ => null,
        };
    }

    private static Rgb ColorFor(string layer) => layer switch
    {
        "ENGRAVE" => EngraveColor,
        "BEND" => BendColor,
        _ => CutColor,
    };

    private static string? Attribute(XElement? element, string name)
        => element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

    private static double ParseDouble(string? value, double fallback)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) && double.IsFinite(result)
            ? result : fallback;

    private static double PositiveDimension(double value, string name)
    {
        if (!double.IsFinite(value) || value <= 0 || value > 1_000_000)
            throw new InvalidDataException($"The .cnest project contains an invalid {name}.");
        return value;
    }

    private static bool IsFinite(params double[] values) => values.All(double.IsFinite);
    private static double Distance(Point2 a, Point2 b) => Distance(a.X, a.Y, b.X, b.Y);
    private static double Distance(double x1, double y1, double x2, double y2) => Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
}