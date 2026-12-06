namespace Consysto.CadPreview.Annotations;

/// <summary>Coordinate system used by a saved dimension annotation.</summary>
public enum AnnotationSpace
{
    Drawing2D,
    Model3D,
}

/// <summary>Semantic kind of a dimension, independent of how a particular viewer draws it.</summary>
public enum DimensionKind
{
    Linear,
    Horizontal,
    Vertical,
    Diameter,
    Radius,
    Angular,
    Ordinate,
    Overall,
}

/// <summary>Stable, serializable dimension style. Lengths are expressed in device-independent pixels.</summary>
public sealed record DimensionStyle
{
    public string Color { get; init; } = "#FF1683D8";
    public double TextHeight { get; init; } = 12;
    public double LineWidth { get; init; } = 1.5;
    public double ArrowSize { get; init; } = 6;
    public string FontFamily { get; init; } = "Segoe UI";
    public int Precision { get; init; } = 2;
    public bool ShowUnits { get; init; } = true;
}

/// <summary>
/// A persistent dimension. AnchorPoints and Placement are model-space coordinates (2 values for 2D,
/// 3 for 3D); they are never screen pixels. GeometryReferenceTokens optionally identify source topology
/// (for example a CAD face/edge reference) so a viewer can try to restore associative attachment.
/// </summary>
public sealed record DimensionAnnotation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public AnnotationSpace Space { get; init; }
    public DimensionKind Kind { get; init; } = DimensionKind.Linear;
    public required double[][] AnchorPoints { get; init; }
    public required double[] Placement { get; init; }
    public string? GeometryReference { get; init; }
    public string? LabelOverride { get; init; }
    public DimensionStyle Style { get; init; } = new();

    public void Validate()
    {
        int dimensions = Space == AnnotationSpace.Drawing2D ? 2 : 3;
        int minimumAnchors = Kind switch
        {
            DimensionKind.Angular => 3,
            DimensionKind.Diameter or DimensionKind.Radius => 1,
            DimensionKind.Ordinate => 1,
            _ => 2,
        };
        if (AnchorPoints is null || AnchorPoints.Length < minimumAnchors)
            throw new InvalidDataException($"{Kind} requires at least {minimumAnchors} anchor point(s).");
        if (AnchorPoints.Any(point => point is null || point.Length != dimensions || point.Any(value => !double.IsFinite(value))))
            throw new InvalidDataException($"{Space} anchor points must contain {dimensions} finite coordinates.");
        if (Placement is null || Placement.Length != dimensions || Placement.Any(value => !double.IsFinite(value)))
            throw new InvalidDataException($"{Space} placement must contain {dimensions} finite coordinates.");
        if (Style is null || !double.IsFinite(Style.TextHeight) || Style.TextHeight <= 0 ||
            !double.IsFinite(Style.LineWidth) || Style.LineWidth <= 0 ||
            !double.IsFinite(Style.ArrowSize) || Style.ArrowSize <= 0 || Style.Precision is < 0 or > 8)
            throw new InvalidDataException("Dimension style contains invalid values.");
    }
}

/// <summary>All annotations belonging to one source file. Kept separately from the source CAD document.</summary>
public sealed record DimensionAnnotationDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string SourceIdentity { get; init; }
    public string? GeometryFingerprint { get; init; }
    public bool AreDimensionsVisible { get; init; } = true;
    public List<DimensionAnnotation> Dimensions { get; init; } = [];

    public void Validate()
    {
        if (SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported annotation schema version: {SchemaVersion}.");
        if (string.IsNullOrWhiteSpace(SourceIdentity))
            throw new InvalidDataException("Annotation document has no source identity.");
        if (Dimensions is null)
            throw new InvalidDataException("Annotation list is missing.");
        if (Dimensions.Count > 100_000)
            throw new InvalidDataException("Annotation document exceeds the 100,000 dimension limit.");
        var ids = new HashSet<Guid>();
        foreach (var dimension in Dimensions)
        {
            dimension.Validate();
            if (!ids.Add(dimension.Id))
                throw new InvalidDataException($"Duplicate dimension identifier: {dimension.Id}.");
        }
    }
}
