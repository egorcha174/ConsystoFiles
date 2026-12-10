using Consysto.CadPreview.Annotations;
using Consysto.CadPreview.Drawing;
using Consysto.CadPreview.Mesh;

var mesh = new Mesh3D([new(-1, -1, 0), new(1, -1, 0), new(0, 1, 0)], MeshUp.Z);
var rasterizer = new MeshRasterizer();
int checks = 0;

var normal = rasterizer.RenderFrame(mesh, 320, 240, MeshView.Home, MeshFit.Sphere, 2);
Check(normal.Width == 320 && normal.Height == 240, "ordinary preview keeps its dimensions");
Check(normal.Pixels.Where((_, i) => i % 4 == 3).Any(alpha => alpha != 0), "triangle is visible");
Check(normal.Pixels.Length == normal.Width * normal.Height * 4, "BGRA buffer matches dimensions");

foreach (var (width, height, samples) in new[]
{
	(7680, 4320, 2),
	(int.MaxValue, int.MaxValue, 4),
	(int.MaxValue, 1, 4),
	(1, int.MaxValue, 4),
	(3840, 2160, 1),
	(4096, 4096, 4),
})
{
	var frame = rasterizer.RenderFrame(Mesh3D.Empty, width, height, MeshView.Home, MeshFit.Sphere, samples);
	Check(frame.Width > 0 && frame.Height > 0, "large preview has positive dimensions");
	Check((long)frame.Width * frame.Height * samples * samples <= 4 * 1024 * 1024, "large preview stays within sample budget");
	Check(frame.Pixels.Length == (long)frame.Width * frame.Height * 4, "large preview has a complete BGRA buffer");
}

var resized = rasterizer.RenderFrame(mesh, 80, 60, MeshView.Home, MeshFit.Sphere, 2);
Check(resized.Pixels.Length == 80 * 60 * 4, "small preview releases oversized output buffer");
var minimum = rasterizer.RenderFrame(Mesh3D.Empty, 0, -1, MeshView.Home, MeshFit.Sphere, 0);
Check(minimum.Width == 1 && minimum.Height == 1 && minimum.Pixels.Length == 4, "empty control dimensions are safe");

foreach (var mode in Enum.GetValues<MeshRenderMode>())
{
	var modeFrame = rasterizer.RenderFrame(mesh, 160, 120, MeshView.Home, MeshFit.Sphere, 2, mode);
	Check(modeFrame.Width == 160 && modeFrame.Height == 120, $"render mode {mode} keeps dimensions");
	Check(modeFrame.Pixels.Where((_, i) => i % 4 == 3).Any(alpha => alpha != 0), $"render mode {mode} draws visible pixels");
}

var drawingDimension = new DimensionAnnotation
{
	Space = AnnotationSpace.Drawing2D,
	Kind = DimensionKind.Linear,
	AnchorPoints = [[0, 0], [120, 45]],
	Placement = [60, 70],
};
var modelDimension = new DimensionAnnotation
{
	Space = AnnotationSpace.Model3D,
	Kind = DimensionKind.Angular,
	AnchorPoints = [[0, 0, 0], [10, 0, 0], [10, 10, 0]],
	Placement = [4, 4, 2],
	GeometryReference = "face:top;edge:outer-01",
};
var annotationDocument = new DimensionAnnotationDocument
{
	SourceIdentity = @"C:\CAD\part.step",
	GeometryFingerprint = "sha256:example",
	Dimensions = [drawingDimension, modelDimension],
};
annotationDocument.Validate();
Check(annotationDocument.Dimensions.Count == 2, "one annotation document can contain both 2D and 3D dimensions");
Check(annotationDocument.Dimensions.All(d => d.AnchorPoints.All(p => p.All(double.IsFinite))), "dimension anchors remain finite model-space coordinates");
Check(modelDimension.GeometryReference is not null, "3D annotations can retain a topology association token");

var overallDrawing = new Drawing2D { SourcePath = "part.dxf", Version = "test", Space = "Model" };
overallDrawing.Curves.Add(new DrawingCurve { Shape = CurveShape.Line, Points = [new Point2(10, 20), new Point2(110, 220)], Length = 223.6, Layer = "CUT" });
overallDrawing.Curves.Add(new DrawingCurve { Shape = CurveShape.Line, Points = [new Point2(10, 20), new Point2(10, 220)], Length = 200, Layer = "CUT" });
var overallDimensions = OverallDimensionFactory.Create(overallDrawing);
Check(overallDimensions.Length == 2, "overall dimension command creates length and width");
Check(overallDimensions[0].Kind == DimensionKind.Horizontal && overallDimensions[1].Kind == DimensionKind.Vertical, "overall dimensions keep horizontal and vertical semantics");
Check(Math.Abs(overallDimensions[0].AnchorPoints[1][0] - overallDimensions[0].AnchorPoints[0][0] - 100) < 1e-9, "overall length uses the maximum geometry width");
Check(Math.Abs(overallDimensions[1].AnchorPoints[1][1] - overallDimensions[1].AnchorPoints[0][1] - 200) < 1e-9, "overall width uses the maximum geometry height");
Check(overallDimensions[0].Placement[1] < 20 && overallDimensions[1].Placement[0] > 110, "overall dimensions are offset outside the contour");
foreach (var dimension in overallDimensions) dimension.Validate();
var radiusDimension = new DimensionAnnotation
{
	Space = AnnotationSpace.Model3D,
	Kind = DimensionKind.Radius,
	AnchorPoints = [[0, 0, 0], [0, 0, 1], [4, 0, 0]],
	Placement = [0, 0, 0],
	LabelOverride = "R 4 mm",
};
var diameterDimension = radiusDimension with { Kind = DimensionKind.Diameter, LabelOverride = "Ø 8 mm" };
var angularDimension = new DimensionAnnotation
{
	Space = AnnotationSpace.Model3D,
	Kind = DimensionKind.Angular,
	AnchorPoints = [[0, 0, 0], [1, 0, 0], [0, 0, 0], [0, 1, 0]],
	Placement = [0, 0, 0],
	LabelOverride = "90°",
};
radiusDimension.Validate();
diameterDimension.Validate();
angularDimension.Validate();
Check(radiusDimension.AnchorPoints.Length == 3, "radius dimensions retain centre, normal and radial reference");
Check(diameterDimension.Kind == DimensionKind.Diameter, "diameter dimensions remain distinct from radius dimensions");
Check(angularDimension.AnchorPoints.Length == 4, "angular dimensions retain both picked points and surface normals");

bool rejectedWrongCoordinateCount = false;
try
{
	(drawingDimension with { AnchorPoints = [[0, 0, 0], [1, 1, 1]] }).Validate();
}
catch (InvalidDataException)
{
	rejectedWrongCoordinateCount = true;
}
Check(rejectedWrongCoordinateCount, "2D annotations reject 3D screen-independent coordinates");

bool rejectedDuplicateIds = false;
try
{
	(annotationDocument with { Dimensions = [drawingDimension, drawingDimension] }).Validate();
}
catch (InvalidDataException)
{
	rejectedDuplicateIds = true;
}
Check(rejectedDuplicateIds, "annotation documents reject duplicate dimension IDs");

Console.WriteLine($"PASS: {checks} checks");

foreach (var arg in args)
{
	if (!File.Exists(arg))
		continue;
	var content = Consysto.CadPreview.CadPreviewSource.Load(arg);
	if (content.Drawing is { } drw)
	{
		Check(drw.Primitives.Count > 0 && !drw.Bounds.IsEmpty, $"CAD drawing loaded from {Path.GetFileName(arg)}");
		Console.WriteLine($"LOADED 2D {Path.GetFileName(arg)}: {drw.Primitives.Count} primitives, size=({drw.Bounds.Width:0.##} x {drw.Bounds.Height:0.##}) mm");
	}
	else
	{
		Check(content.Mesh is { IsEmpty: false }, $"Inventor/CAD mesh loaded from {Path.GetFileName(arg)}");
		var m = content.Mesh!;
		var size = m.Max - m.Min;
		Console.WriteLine($"LOADED {Path.GetFileName(arg)}: {m.TriangleCount} tris, size=({size.X:0.##}, {size.Y:0.##}, {size.Z:0.##}) mm");
	}
}

void Check(bool condition, string description)
{
	if (!condition)
		throw new InvalidOperationException(description);
	checks++;
}
