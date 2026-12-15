using System.Numerics;
using Consysto.CadPreview.Drawing;
using Consysto.CadPreview.Annotations;
using System.Globalization;
using Microsoft.Graphics.Canvas.Text;
using Windows.UI;
using Consysto.CadPreview.Mesh;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Svg;
using Microsoft.UI;
using Windows.Foundation;
using Windows.Data.Pdf;
using Windows.Graphics.DirectX;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Consysto.CadPreview.WinUI;

/// <summary>
/// Off-screen PNG thumbnails: a drawing on a white sheet, a shaded mesh, an image embedded in the file,
/// or the first page of a document that is a PDF inside.
/// </summary>
public static class CadThumbnailRenderer
{
    public static async Task<byte[]?> RenderDrawingAsync(Drawing2D drawing, int size, DimensionAnnotationDocument? annotations = null, double dimensionTextScale = 1.0)
    {
        if (drawing.Bounds.IsEmpty || size < 8)
            return null;

        var device = CanvasDevice.GetSharedDevice();
        using var target = new CanvasRenderTarget(device, size, size, 96);
        using (var painter = new DrawingPainter(device, drawing))
        using (var session = target.CreateDrawingSession())
        {
            session.Clear(Colors.White);
            var dimensions = annotations is { AreDimensionsVisible: true } ? annotations.Dimensions.Where(d => d.Space == AnnotationSpace.Drawing2D && d.AnchorPoints.Length >= 2).ToArray() : [];
            var bounds = drawing.Bounds;
            foreach (var dimension in dimensions)
            {
                foreach (var anchor in dimension.AnchorPoints)
                    if (anchor.Length == 2) bounds.Include(new Point2(anchor[0], anchor[1]));
                if (dimension.Placement.Length == 2)
                    bounds.Include(new Point2(dimension.Placement[0], dimension.Placement[1]));
            }
            if (dimensions.Length > 0)
            {
                double padding = Math.Max(Math.Max(bounds.Width, bounds.Height) * 0.045, 1e-6);
                bounds.MinX -= padding; bounds.MaxX += padding;
                bounds.MinY -= padding; bounds.MaxY += padding;
            }
            float margin = Math.Max(2f, size * 0.035f);
            float width = (float)Math.Max(bounds.Width, 1e-6);
            float height = (float)Math.Max(bounds.Height, 1e-6);
            float scale = Math.Min((size - 2 * margin) / width, (size - 2 * margin) / height);
            var viewportLeft = (size - width * scale) / 2;
            var viewportTop = (size - height * scale) / 2;
            var origin = new Vector2(viewportLeft + (float)(drawing.Bounds.MinX - bounds.MinX) * scale, viewportTop + (float)(bounds.MaxY - drawing.Bounds.MinY) * scale);
            painter.Paint(session, scale, origin, rgb => CadDrawingView.Ink(rgb, darkTheme: false));
            if (dimensions.Length > 0)
            {
                foreach (var dimension in dimensions)
                {
                    var a = dimension.AnchorPoints[0];
                    var b = dimension.AnchorPoints[1];
                    var placement = dimension.Placement;
                    if (a.Length != 2 || b.Length != 2 || placement.Length != 2)
                        continue;
                    Vector2 Map(double x, double y) => new((float)((x - bounds.MinX) * scale + (size - width * scale) / 2), (float)((bounds.MaxY - y) * scale + (size - height * scale) / 2));
                    var p1 = Map(a[0], a[1]);
                    var p2 = Map(b[0], b[1]);
                    var requestedPlacement = Map(placement[0], placement[1]);
                    var direction = p2 - p1;
                    float anchorLength = direction.Length();
                    if (anchorLength < 0.01f)
                        continue;
                    direction /= anchorLength;
                    var normal = new Vector2(-direction.Y, direction.X);
                    var offset = normal * Vector2.Dot(requestedPlacement - p1, normal);
                    var dimA = p1 + offset;
                    var dimB = p2 + offset;
                    var color = ParseColor(dimension.Style.Color);
                    float lineWidth = (float)Math.Clamp(dimension.Style.LineWidth * Math.Max(0.55, size / 256d), 0.55, 2.2);
                    float arrowSize = (float)Math.Clamp(dimension.Style.ArrowSize * Math.Max(0.55, size / 256d), 2.5, 7.0);
                    session.DrawLine(p1, dimA, color, lineWidth);
                    session.DrawLine(p2, dimB, color, lineWidth);
                    session.DrawLine(dimA, dimB, color, lineWidth);
                    DrawArrow(session, dimA, dimB, color, arrowSize);
                    DrawArrow(session, dimB, dimA, color, arrowSize);
                    double value = Math.Sqrt(Math.Pow(b[0] - a[0], 2) + Math.Pow(b[1] - a[1], 2)) * (drawing.MillimetersPerUnit ?? 1);
                    string label = dimension.LabelOverride ?? value.ToString("F" + dimension.Style.Precision, CultureInfo.CurrentCulture) + (dimension.Style.ShowUnits ? " mm" : "");
                    var midpoint = (dimA + dimB) / 2;
                    double clampedScale = Math.Clamp(dimensionTextScale, 0.5, 2.5);
                    float textSize = (float)Math.Clamp(dimension.Style.TextHeight * Math.Max(0.55, size / 256d) * clampedScale, 5 * clampedScale, 12 * clampedScale);
                    textSize = Math.Min(textSize, Math.Max(4f, anchorLength / Math.Max(label.Length * 0.68f, 1)));
                    float textWidth = Math.Max(textSize * 2, label.Length * textSize * 0.62f + 4);
                    float textHeight = textSize * 1.45f;
                    var textRect = new Rect(midpoint.X - textWidth / 2, midpoint.Y - textHeight / 2, textWidth, textHeight);
                    var previousTransform = session.Transform;
                    session.Transform = Matrix3x2.CreateRotation(MathF.Atan2(direction.Y, direction.X), midpoint);
                    session.FillRectangle(textRect, Colors.White);
                    session.DrawText(label, textRect, color, new CanvasTextFormat
                    {
                        FontSize = textSize,
                        FontFamily = dimension.Style.FontFamily,
                        HorizontalAlignment = CanvasHorizontalAlignment.Center,
                        VerticalAlignment = CanvasVerticalAlignment.Center,
                    });
                    session.Transform = previousTransform;
                }
            }
        }

        return await EncodePngAsync(target);
    }

    private static Color ParseColor(string value)
    {
        try { return ColorHelper.FromArgb(Convert.ToByte(value.Substring(1, 2), 16), Convert.ToByte(value.Substring(3, 2), 16), Convert.ToByte(value.Substring(5, 2), 16), Convert.ToByte(value.Substring(7, 2), 16)); }
        catch { return Color.FromArgb(255, 22, 131, 216); }
    }

    private static void DrawArrow(CanvasDrawingSession session, Vector2 tip, Vector2 toward, Color color, float length)
    {
        var direction = Vector2.Normalize(toward - tip);
        if (!float.IsFinite(direction.X) || !float.IsFinite(direction.Y)) return;
        var back = tip + direction * length;
        var side = new Vector2(-direction.Y, direction.X) * (length * 0.45f);
        session.DrawLine(tip, back + side, color, 1);
        session.DrawLine(tip, back - side, color, 1);
    }

    public static async Task<byte[]?> RenderMeshAsync(Mesh3D mesh, int size)
    {
        if (mesh.IsEmpty || size < 8)
            return null;

        // The rasterizer is pure CPU work; keep it off the caller's thread.
        var image = await Task.Run(() => MeshRasterizer.RenderThumbnail(mesh, size, size));
        using var bitmap = CanvasBitmap.CreateFromBytes(CanvasDevice.GetSharedDevice(), image.Pixels, image.Width, image.Height, DirectXPixelFormat.B8G8R8A8UIntNormalized);
        return await EncodePngAsync(bitmap);
    }

    public static async Task<byte[]?> RenderImageAsync(byte[] imageFile, int size)
    {
        var device = CanvasDevice.GetSharedDevice();
        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input))
        {
            writer.WriteBytes(imageFile);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        input.Seek(0);

        using var bitmap = await CanvasBitmap.LoadAsync(device, input);
        float scale = Math.Min((float)size / bitmap.SizeInPixels.Width, (float)size / bitmap.SizeInPixels.Height);
        float width = bitmap.SizeInPixels.Width * scale;
        float height = bitmap.SizeInPixels.Height * scale;

        using var target = new CanvasRenderTarget(device, size, size, 96);
        using (var session = target.CreateDrawingSession())
        {
            session.Clear(Colors.Transparent);
            session.DrawImage(bitmap, new Rect((size - width) / 2, (size - height) / 2, width, height), bitmap.Bounds, 1f, CanvasImageInterpolation.HighQualityCubic);
        }

        return await EncodePngAsync(target);
    }

    /// <summary>
    /// A vector picture, drawn at the asked size. The engine of the system understands the common part of SVG —
    /// shapes, paths, fills, strokes — which is what a drawing or a logo is made of. Effects and text laid out by
    /// style sheets may come out plainer than in a browser; a picture that cannot be read at all returns nothing.
    /// </summary>
    public static async Task<byte[]?> RenderSvgAsync(string path, int size)
    {
        if (size < 8)
            return null;

        var device = CanvasDevice.GetSharedDevice();
        if (!CanvasSvgDocument.IsSupported(device))
            return null;

        var markup = await File.ReadAllTextAsync(path);
        // Style sheets and a DOCTYPE (CorelDRAW, Inkscape) are beyond the system engine: they are rewritten into attributes
        try { markup = Consysto.CadPreview.Artwork.SvgNormalizer.Normalize(markup); }
        catch (System.Xml.XmlException) { }
        using var document = CanvasSvgDocument.LoadFromXml(device, markup);

        using var target = new CanvasRenderTarget(device, size, size, 96);
        using (var session = target.CreateDrawingSession())
        {
            session.Clear(Colors.Transparent);
            // A picture without a size of its own is fitted to the square it is asked for
            session.DrawSvg(document, new Size(size, size));
        }

        return await EncodePngAsync(target);
    }

    /// <summary>
    /// The first page of a PDF-shaped document, drawn on white. Used for Adobe Illustrator files, which are PDFs
    /// inside: the artwork is their first page.
    /// </summary>
    public static async Task<byte[]?> RenderPdfPageAsync(string path, int size)
    {
        if (size < 8)
            return null;

        var file = await StorageFile.GetFileFromPathAsync(path);
        var document = await PdfDocument.LoadFromFileAsync(file);
        if (document.PageCount == 0)
            return null;

        using var page = document.GetPage(0);
        var options = new PdfPageRenderOptions { BackgroundColor = Colors.White };
        // The longer side is asked for, so a page of any shape comes back fitting the square
        if (page.Size.Width >= page.Size.Height)
            options.DestinationWidth = (uint)size;
        else
            options.DestinationHeight = (uint)size;

        using var drawn = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(drawn, options);
        drawn.Seek(0);

        var device = CanvasDevice.GetSharedDevice();
        using var bitmap = await CanvasBitmap.LoadAsync(device, drawn);

        using var target = new CanvasRenderTarget(device, size, size, 96);
        using (var session = target.CreateDrawingSession())
        {
            session.Clear(Colors.Transparent);
            session.DrawImage(bitmap, new Rect(
                (size - bitmap.SizeInPixels.Width) / 2.0,
                (size - bitmap.SizeInPixels.Height) / 2.0,
                bitmap.SizeInPixels.Width,
                bitmap.SizeInPixels.Height));
        }

        return await EncodePngAsync(target);
    }

    private static async Task<byte[]> EncodePngAsync(CanvasBitmap bitmap)
    {
        using var stream = new InMemoryRandomAccessStream();
        await bitmap.SaveAsync(stream, CanvasBitmapFileFormat.Png);
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }
}
