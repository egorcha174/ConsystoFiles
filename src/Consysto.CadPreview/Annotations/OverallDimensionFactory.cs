using Consysto.CadPreview.Drawing;

namespace Consysto.CadPreview.Annotations;

/// <summary>Creates the two orthogonal overall dimensions around the geometry of a 2D drawing.</summary>
public static class OverallDimensionFactory
{
    public static DimensionAnnotation[] Create(Drawing2D drawing)
    {
        ArgumentNullException.ThrowIfNull(drawing);
        var bounds = Bounds2.Empty;
        foreach (var curve in drawing.Curves)
            foreach (var point in curve.Points)
                bounds.Include(point);

        if (bounds.IsEmpty || bounds.Width <= 1e-9 || bounds.Height <= 1e-9)
            return [];

        double offset = Math.Max(bounds.Width, bounds.Height) * 0.10;
        var style = new DimensionStyle
        {
            Precision = 0,
            TextHeight = 11,
            ArrowSize = 6,
            LineWidth = 1.25,
            ShowUnits = true,
        };

        return
        [
            new DimensionAnnotation
            {
                Space = AnnotationSpace.Drawing2D,
                Kind = DimensionKind.Horizontal,
                AnchorPoints = [[bounds.MinX, bounds.MinY], [bounds.MaxX, bounds.MinY]],
                Placement = [(bounds.MinX + bounds.MaxX) / 2, bounds.MinY - offset],
                Style = style,
            },
            new DimensionAnnotation
            {
                Space = AnnotationSpace.Drawing2D,
                Kind = DimensionKind.Vertical,
                AnchorPoints = [[bounds.MaxX, bounds.MinY], [bounds.MaxX, bounds.MaxY]],
                Placement = [bounds.MaxX + offset, (bounds.MinY + bounds.MaxY) / 2],
                Style = style,
            },
        ];
    }
}
