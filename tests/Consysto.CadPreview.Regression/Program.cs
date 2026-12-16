using Consysto.CadPreview.Annotations;
using Consysto.CadPreview.Drawing;
using System.Numerics;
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

// Measuring. Front view of a Z-up mesh: the viewer looks along +Y, so the face nearest to it has the smallest Y.
var front = new MeshView(0, 0, 1, 0, 0);
foreach (var centre in new[] { Vector3.Zero, new Vector3(250_000, -180_000, 90_000) })
{
	var box = Box(centre, new Vector3(40, 20, 10));
	var boxMeasure = new MeshMeasure(box);
	var boxView = MeshProjection.Create(box, 400, 300, front, MeshFit.Sphere);

	// The middle of the screen is off every corner and edge, so the pick stays on the face.
	var middle = boxMeasure.Pick(boxView, new Vector2(200, 150), 1);
	Check(middle is { Snap: MeshSnap.Face }, "pick in the middle of a box hits a face");
	Check(MathF.Abs(middle!.Value.Point.Y - (centre.Y - 10)) < 0.01f, "pick hits the face towards the viewer, not the one behind");
	Check(MathF.Abs(middle.Value.Point.X - centre.X) < 0.05f && MathF.Abs(middle.Value.Point.Z - centre.Z) < 0.05f, "picked point lies under the cursor, also far from the origin");
	Check(Vector3.Dot(middle.Value.Normal, -Vector3.UnitY) > 0.99f, "picked normal faces the viewer");
	Check(boxMeasure.Pick(boxView, new Vector2(5, 5), 1) is null, "pick beside the model hits nothing");

	var cornerOnScreen = boxView.ToScreen(centre + new Vector3(-20, -10, 5));
	var corner = boxMeasure.Pick(boxView, cornerOnScreen + new Vector2(2, 2), 8);
	Check(corner is { Snap: MeshSnap.Vertex } && Vector3.Distance(corner.Value.Point, centre + new Vector3(-20, -10, 5)) < 0.01f, "pick near a corner snaps to it");
}

var cube = Box(Vector3.Zero, new Vector3(20, 20, 20));
var cubeMeasure = new MeshMeasure(cube);
var corner3 = MeshProjection.Create(cube, 400, 400, MeshView.Home, MeshFit.Sphere);
var faceTowardViewer = cubeMeasure.Pick(corner3, corner3.ToScreen(new Vector3(0, -10, 0)), 1);
var faceOnTop = cubeMeasure.Pick(corner3, corner3.ToScreen(new Vector3(0, 0, 10)), 1);
Check(faceTowardViewer is { Snap: MeshSnap.Face } && faceOnTop is { Snap: MeshSnap.Face }, "two faces of a cube are picked");
Check(MathF.Abs(cubeMeasure.Angle(faceTowardViewer!.Value, faceOnTop!.Value) - 90) < 0.1f, "faces of a cube meet at 90 degrees");

// A tube: the wall and both rims are circles of the outer radius.
var tube = Cylinder(Vector3.Zero, 12.5f, 30, 48);
var tubeMeasure = new MeshMeasure(tube);
var tubeView = MeshProjection.Create(tube, 400, 400, front, MeshFit.Sphere);
var wall = tubeMeasure.Pick(tubeView, tubeView.ToScreen(new Vector3(0, -12.5f, 0)), 1);
Check(wall is { Snap: MeshSnap.Face }, "the wall of a tube is picked");
var wallCircle = tubeMeasure.FindCircle(wall!.Value);
Check(wallCircle is { } c1 && MathF.Abs(c1.Radius - 12.5f) < 0.05f, "radius is found from the wall");
Check(tubeMeasure.FindHole(wall.Value) is { } h1 && Vector3.Distance(h1.Center with { Z = 0 }, Vector3.Zero) < 0.05f, "a click on the wall finds the axis");

var rimPoint = new Vector3(0, -12.5f, 15);
var rim = tubeMeasure.Pick(tubeView, tubeView.ToScreen(rimPoint) + new Vector2(0, 1), 6);
Check(rim is { Snap: MeshSnap.Edge or MeshSnap.Vertex }, "the rim of a tube is snapped to");
var rimCircle = tubeMeasure.FindHole(rim!.Value);
Check(rimCircle is { } c2 && MathF.Abs(c2.Radius - 12.5f) < 0.05f && MathF.Abs(c2.Center.Z - 15) < 0.01f, "the rim is followed all the way round");

Check(MeshMeasure.CircleThrough(new Vector3(5, 0, 0), new Vector3(0, 5, 0), new Vector3(-5, 0, 0)) is { } through && MathF.Abs(through.Radius - 5) < 1e-4f && through.Center.Length() < 1e-4f, "circle through three points");
Check(MeshMeasure.CircleThrough(Vector3.Zero, Vector3.UnitX, 2 * Vector3.UnitX) is null, "no circle through three points on a line");

var empty = new MeshMeasure(Mesh3D.Empty);
Check(empty.Pick(MeshProjection.Create(Mesh3D.Empty, 100, 100, front, MeshFit.Sphere), new Vector2(50, 50), 8) is null, "nothing is picked on an empty mesh");

// Broken numbers in a mesh file drop their triangle instead of breaking the frame and every measurement.
var stl = Path.Combine(Path.GetTempPath(), $"consysto-regression-{Environment.ProcessId}.stl");
try
{
	File.WriteAllText(stl, """
		solid broken
		facet normal 0 0 1
		outer loop
		vertex 0 0 0
		vertex 10 0 0
		vertex 0 10 0
		endloop
		endfacet
		facet normal 0 0 1
		outer loop
		vertex nan 0 0
		vertex 1 0 0
		vertex 0 1 0
		endloop
		endfacet
		facet normal 0 0 1
		outer loop
		vertex 3e38 0 0
		vertex 1 0 0
		vertex 0 1 0
		endloop
		endfacet
		endsolid broken
		""");
	var read = StlReader.Read(stl);
	Check(read.TriangleCount == 1 && float.IsFinite(read.Radius) && MathF.Abs(read.Radius - MathF.Sqrt(200) / 2) < 1e-3f, "NaN and overflowing corners are dropped from STL");
}
finally
{
	File.Delete(stl);
}

var nestingTemp = Path.Combine(Path.GetTempPath(), $"consysto-nesting-preview-{Guid.NewGuid():N}");
Directory.CreateDirectory(nestingTemp);
try
{
    var cnestPath = Path.Combine(nestingTemp, "layout.cnest");
    File.WriteAllText(cnestPath, """
        {
          "Version": 1,
          "Options": { "SheetWidthMm": 200, "SheetHeightMm": 100, "GapMm": 4, "MarginMm": 0 },
          "Sources": [
            {
              "RelativePath": "embedded://nsp/test",
              "Sha256": "EMBEDDED",
              "Quantity": 1,
              "Material": "Steel",
              "ThicknessMm": 1,
              "LayerMap": { "CUT": "Cut" },
              "EmbeddedName": "square",
              "EmbeddedElements": [
                { "Kind": "Line", "Layer": "CUT", "X": 0, "Y": 0, "X2": 10, "Y2": 0 },
                { "Kind": "Line", "Layer": "CUT", "X": 10, "Y": 0, "X2": 10, "Y2": 20 },
                { "Kind": "Line", "Layer": "CUT", "X": 10, "Y": 20, "X2": 0, "Y2": 20 },
                { "Kind": "Line", "Layer": "CUT", "X": 0, "Y": 20, "X2": 0, "Y2": 0 }
              ]
            }
          ],
          "Sheets": [
            { "Index": 0, "Placements": [ { "SourceIndex": 0, "Instance": 1, "X": 10, "Y": 20, "Angle": 90, "Mirrored": false } ], "Graphics": [ { "Id": "11111111-1111-1111-1111-111111111111", "Layer": "ENGRAVE", "Kind": "Rectangle", "X1": 40, "Y1": 25, "X2": 20, "Y2": 12, "CornerRadius": 2 } ] }
          ]
        }
        """);
    Check(Consysto.CadPreview.CadPreviewSource.IsSupported(".cnest"), "Consysto Nesting projects are a supported preview format");
    var cnestContent = Consysto.CadPreview.CadPreviewSource.Load(cnestPath);
    Check(cnestContent.Drawing is { Primitives.Count: > 1 }, "embedded .cnest geometry is rendered into a 2D preview");
    var placedPoints = cnestContent.Drawing!.Primitives.OfType<PolylinePrimitive>()
        .Where(p => p.Layer == "CUT").SelectMany(p => p.Points).ToArray();
    Check(Math.Abs(placedPoints.Min(p => p.X) - 10) < 1e-6 && Math.Abs(placedPoints.Max(p => p.X) - 30) < 1e-6
        && Math.Abs(placedPoints.Min(p => p.Y) - 20) < 1e-6 && Math.Abs(placedPoints.Max(p => p.Y) - 30) < 1e-6,
        ".cnest placements respect their saved position and rotation");
    var sheetGraphic = cnestContent.Drawing.Primitives.OfType<PolylinePrimitive>().First(p => p.Layer == "ENGRAVE");
    Check(sheetGraphic.Points.Length > 10 && cnestContent.Drawing.Layers.Contains("ENGRAVE"),
        ".cnest sheet graphics preserve rounded corners and layer membership");

    var sourceDxfPath = Path.Combine(nestingTemp, "source.dxf");
    var sourceDxf = """
        0
        SECTION
        2
        HEADER
        9
        $ACADVER
        1
        AC1015
        9
        $INSUNITS
        70
        4
        9
        $DWGCODEPAGE
        3
        ANSI_1252
        0
        ENDSEC
        0
        SECTION
        2
        TABLES
        0
        TABLE
        2
        LAYER
        70
        1
        0
        LAYER
        2
        PROFILE
        70
        0
        62
        7
        6
        CONTINUOUS
        0
        ENDTAB
        0
        ENDSEC
        0
        SECTION
        2
        ENTITIES
        0
        LINE
        8
        PROFILE
        10
        0
        20
        0
        30
        0
        11
        20
        21
        0
        31
        0
        0
        LINE
        8
        PROFILE
        10
        20
        20
        0
        30
        0
        11
        20
        21
        10
        31
        0
        0
        LINE
        8
        PROFILE
        10
        20
        20
        10
        30
        0
        11
        0
        21
        10
        31
        0
        0
        LINE
        8
        PROFILE
        10
        0
        20
        10
        30
        0
        11
        0
        21
        0
        31
        0
        0
        ENDSEC
        0
        EOF
        """;
    File.WriteAllText(sourceDxfPath, sourceDxf);
    string sourceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sourceDxfPath)));
    var externalCnestPath = Path.Combine(nestingTemp, "external.cnest");
    File.WriteAllText(externalCnestPath, $$"""
        {
          "Version": 1,
          "Options": { "SheetWidthMm": 100, "SheetHeightMm": 60, "GapMm": 4, "MarginMm": 0 },
          "Sources": [
            { "RelativePath": "source.dxf", "Sha256": "{{sourceHash}}", "Quantity": 1,
              "Material": "Steel", "ThicknessMm": 1, "LayerMap": { "PROFILE": "Cut" } }
          ],
          "Sheets": [
            { "Index": 0, "Placements": [ { "SourceIndex": 0, "Instance": 1, "X": 10, "Y": 15, "Angle": 0 } ] }
          ]
        }
        """);
    var externalCnest = Consysto.CadPreview.CadPreviewSource.Load(externalCnestPath).Drawing!;
    Check(externalCnest.Curves.Count == 4 && Math.Abs(externalCnest.Curves.Sum(c => c.Length) - 60) < 1e-6,
        ".cnest loads referenced DXF geometry and preserves exact cutting lengths");
    string dependencyBefore = Consysto.CadPreview.Nesting.NestingPreviewReader.GetDependencyCacheIdentity(externalCnestPath);
    File.WriteAllText(sourceDxfPath, sourceDxf + " ");
    string dependencyAfter = Consysto.CadPreview.Nesting.NestingPreviewReader.GetDependencyCacheIdentity(externalCnestPath);
    Check(!string.IsNullOrEmpty(dependencyBefore) && dependencyBefore != dependencyAfter,
        ".cnest thumbnail cache identity changes when a referenced DXF changes");
    var inchesDxfPath = Path.Combine(nestingTemp, "source-inches.dxf");
    var inchesDxf = System.Text.RegularExpressions.Regex.Replace(sourceDxf, @"(\$INSUNITS\s*70\s*)4", "${1}1");
    File.WriteAllText(inchesDxfPath, inchesDxf);
    string inchesHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(inchesDxfPath)));
    var inchesCnestPath = Path.Combine(nestingTemp, "soft-import.cnest");
    File.WriteAllText(inchesCnestPath, $$"""
        {
          "Version": 1,
          "Options": { "SheetWidthMm": 1000, "SheetHeightMm": 600, "GapMm": 4, "MarginMm": 0 },
          "Sources": [
            { "RelativePath": "source-inches.dxf", "Sha256": "{{inchesHash}}", "Quantity": 1,
              "Material": "Steel", "ThicknessMm": 1, "LayerMap": { "PROFILE": "Cut" }, "UsedSoftImport": true }
          ],
          "Sheets": [
            { "Index": 0, "Placements": [ { "SourceIndex": 0, "Instance": 1, "X": 10, "Y": 15, "Angle": 0 } ] }
          ]
        }
        """);
    var inchesPreview = Consysto.CadPreview.CadPreviewSource.Load(inchesCnestPath).Drawing!;
    Check(Math.Abs(inchesPreview.Curves.Sum(c => c.Length) - 60 * 25.4) < 1e-5,
        ".cnest soft-import sources use the original millimetre unit conversion");
    var nspPath = Path.Combine(nestingTemp, "raytools.nsp");
    File.WriteAllText(nspPath, """
        <RayToolsProject NormalThickness="1.5" NormalMaterial="Stainless">
          <NestParam nestDis="5" nestDisBoard="10" />
          <GroupNode>
            <PolylineNode>
              <CommonProperty layer="O" tlayer="1" />
              <pListAndBulges>
                <endNode x="-100" y="100" bul="0" />
                <endNode x="200" y="100" bul="0" />
                <endNode x="200" y="200" bul="0" />
                <endNode x="-100" y="200" bul="0" />
                <endNode x="-100" y="100" bul="0" />
              </pListAndBulges>
            </PolylineNode>
            <PolylineNode>
              <CommonProperty layer="I" tlayer="8" tlayerb="ENGRAVE" />
              <pListAndBulges>
                <endNode x="120" y="120" bul="1" />
                <endNode x="160" y="120" bul="0" />
              </pListAndBulges>
            </PolylineNode>
            <PolylineNode>
              <CommonProperty layer="O" tlayer="1" />
              <pListAndBulges>
                <endNode x="220" y="220" bul="1" />
                <endNode x="260" y="220" bul="0" />
              </pListAndBulges>
            </PolylineNode>          </GroupNode>
        </RayToolsProject>
        """);
    Check(Consysto.CadPreview.CadPreviewSource.IsSupported(".nsp"), "RayTools NSP projects are a supported preview format");
    var nspContent = Consysto.CadPreview.CadPreviewSource.Load(nspPath);
    Check(nspContent.Drawing is { Primitives.Count: > 2 }, "RayTools XML contours are rendered into a 2D preview");
    Check(nspContent.Drawing!.Primitives.OfType<PolylinePrimitive>().Any(p => p.Layer == "ENGRAVE" && p.Points.Length > 2),
        "RayTools engraving bulge arcs are tessellated and retain their layer");
    Check(nspContent.Drawing.Curves.Any(c => c.Shape == CurveShape.Arc && Math.Abs(c.Length - 20 * Math.PI) < 1e-6),
        "RayTools cutting arcs keep their exact radius-based length for measurement");
    var normalizedNspPoints = nspContent.Drawing.Primitives.OfType<PolylinePrimitive>()
        .Where(p => p.Layer == "CUT").SelectMany(p => p.Points).ToArray();
    Check(Math.Abs(normalizedNspPoints.Min(p => p.X) - 10) < 1e-6
        && Math.Abs(normalizedNspPoints.Min(p => p.Y) - 10) < 1e-6,
        "RayTools projects normalize both axes when either axis starts below zero");
}
finally
{
    Directory.Delete(nestingTemp, recursive: true);
}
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

static Mesh3D Box(Vector3 centre, Vector3 size)
{
	var h = size / 2;
	Vector3 P(int x, int y, int z) => centre + new Vector3(x == 0 ? -h.X : h.X, y == 0 ? -h.Y : h.Y, z == 0 ? -h.Z : h.Z);
	var quads = new (Vector3, Vector3, Vector3, Vector3)[]
	{
		(P(0, 0, 0), P(1, 0, 0), P(1, 0, 1), P(0, 0, 1)),
		(P(1, 1, 0), P(0, 1, 0), P(0, 1, 1), P(1, 1, 1)),
		(P(0, 1, 0), P(0, 0, 0), P(0, 0, 1), P(0, 1, 1)),
		(P(1, 0, 0), P(1, 1, 0), P(1, 1, 1), P(1, 0, 1)),
		(P(0, 0, 1), P(1, 0, 1), P(1, 1, 1), P(0, 1, 1)),
		(P(0, 1, 0), P(1, 1, 0), P(1, 0, 0), P(0, 0, 0)),
	};
	var vertices = new List<Vector3>();
	foreach (var (a, b, c, d) in quads)
		vertices.AddRange([a, b, c, a, c, d]);
	return new Mesh3D([.. vertices], MeshUp.Z);
}

// A closed cylinder standing on its axis along Z, its middle at the given point.
static Mesh3D Cylinder(Vector3 centre, float radius, float height, int segments)
{
	var vertices = new List<Vector3>();
	Vector3 Rim(int i, float z) => centre + new Vector3(radius * MathF.Cos(i * 2 * MathF.PI / segments), radius * MathF.Sin(i * 2 * MathF.PI / segments), z);
	float bottom = -height / 2, top = height / 2;
	for (int i = 0; i < segments; i++)
	{
		var (a, b, c, d) = (Rim(i, bottom), Rim(i + 1, bottom), Rim(i + 1, top), Rim(i, top));
		vertices.AddRange([a, b, c, a, c, d]);
		vertices.AddRange([centre + new Vector3(0, 0, top), d, c]);
		vertices.AddRange([centre + new Vector3(0, 0, bottom), b, a]);
	}

	return new Mesh3D([.. vertices], MeshUp.Z);
}
