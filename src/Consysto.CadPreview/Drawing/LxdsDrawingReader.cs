using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace Consysto.CadPreview.Drawing;

/// <summary>
/// Reads CypCut / BoChu <c>.lxds</c> laser-cutting / nesting archives directly into a <see cref="Drawing2D"/>
/// (supporting both <c>Nest2D/Results</c> multi-sheet layouts and <c>Model2D</c> scenes).
/// </summary>
public static class LxdsDrawingReader
{
	private const uint MagicRecord = 0xD1D1D1D1u;
	private const uint MagicSection = 0xC1C1C1C1u;
	private const uint MagicSecEnd = 0xC0C0C0C0u;
	private const long MaximumFileBytes = 256 * 1024 * 1024;

	private static readonly Rgb CutColor = new(34, 150, 72);
	private static readonly Rgb EngraveColor = new(215, 130, 20);
	private static readonly Rgb BendColor = new(45, 115, 210);
	private static readonly Rgb SheetFrameColor = new(140, 148, 160);

	private enum SegKind { Line, Circle, Arc }

	private readonly record struct LxdsSeg(
		SegKind Kind,
		string Layer,
		uint ChannelPort,
		double X, double Y,
		double X2 = 0, double Y2 = 0,
		double Radius = 0,
		double StartDeg = 0,
		double SweepDeg = 0);

	public static bool IsSupported(string? extension)
		=> extension is not null && extension.Equals(".lxds", StringComparison.OrdinalIgnoreCase);

	public static Drawing2D Load(string path)
	{
		var drawing = new Drawing2D
		{
			SourcePath = path,
			Version = "LXDS",
			Space = "Model",
			MillimetersPerUnit = 1.0,
		};

		try
		{
			var file = new FileInfo(path);
			if (!file.Exists || file.Length == 0 || file.Length > MaximumFileBytes)
				return drawing;

			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

			var shapesXmlEntry = FindEntry(zip, "Shapes2D/content.xml");
			var shapesBinEntry = FindEntry(zip, "Shapes2D/data.bin");
			var geomBinEntry = FindEntry(zip, "Geometry2D/data.bin");
			if (shapesXmlEntry is null || shapesBinEntry is null || geomBinEntry is null)
				return drawing;

			byte[] shapesBin = ReadEntryBytes(shapesBinEntry);
			byte[] geomBin = ReadEntryBytes(geomBinEntry);
			var shapesDoc = LoadXml(shapesXmlEntry);

			var decodedShapes = new Dictionary<int, List<LxdsSeg>>();
			foreach (var el in shapesDoc.Root?.Elements() ?? [])
			{
				string cls = el.Name.LocalName;
				if (cls == "MD5") continue;
				int handle = ParseInt((string?)el.Attribute("Handle"), -1);
				long dataAddr = ParseLong((string?)el.Attribute("DataAddr"), -1);
				long geoAddr = ParseLong((string?)el.Attribute("GeoAddr"), -1);
				if (handle < 0 || dataAddr < 0 || geoAddr < 0) continue;

				string? xmlLayer = (string?)el.Attribute("LayerName");
				var (channel, closed) = ParseShapeMeta(shapesBin, (int)dataAddr);
				if (channel == 0) continue;

				string layer = MapChannelToLayer(channel, xmlLayer);
				var segs = DecodeGeometryRecord(geomBin, (int)geoAddr, layer, channel, closed);
				if (segs.Count > 0)
					decodedShapes[handle] = segs;
			}

			var blocksByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
			var blocksEntry = FindEntry(zip, "Blocks/content.xml");
			if (blocksEntry is not null)
			{
				var blocksDoc = LoadXml(blocksEntry);
				foreach (var bEl in blocksDoc.Root?.Elements("Block") ?? [])
				{
					string bName = (string?)bEl.Attribute("Name") ?? string.Empty;
					if (string.IsNullOrWhiteSpace(bName)) continue;
					var handles = new List<int>();
					foreach (var sRef in bEl.Element("Shapes")?.Elements("Shape") ?? [])
					{
						int sh = ParseInt((string?)sRef.Attribute("Handle"), -1);
						if (sh >= 0) handles.Add(sh);
					}
					blocksByName[bName] = handles;
				}
			}

			var nestResultsEntry = FindEntry(zip, "Nest2D/Results/content.xml");
			var nestResultNodes = nestResultsEntry is not null
				? (LoadXml(nestResultsEntry).Root?.Elements("NestResult").ToList() ?? [])
				: [];

			if (nestResultNodes.Count > 0)
			{
				double offsetX = 0;
				foreach (var nr in nestResultNodes)
				{
					int idx = ParseInt((string?)nr.Attribute("Index"), 1);
					double sx = ParseDouble((string?)nr.Attribute("SizeX"), 1500);
					double sy = ParseDouble((string?)nr.Attribute("SizeY"), 3000);
					var sheetXml = FindEntry(zip, $"Nest2D/Results/{idx}/content.xml");
					if (sheetXml is null) continue;

					var sDoc = LoadXml(sheetXml);
					var segs = ExtractSceneSegments(sDoc.Root?.Element("Shapes"), blocksByName, decodedShapes);
					bool rotateLandscape = sx < sy;
					double sheetW = rotateLandscape ? sy : sx;
					double sheetH = rotateLandscape ? sx : sy;

					// Draw sheet outline
					AddSheetOutline(drawing, offsetX, 0, sheetW, sheetH);

					foreach (var rawSeg in segs)
					{
						var seg = rotateLandscape ? InversePortrait(rawSeg, sx) : rawSeg;
						EmitSegment(drawing, seg, offsetX, 0);
					}

					offsetX += sheetW + Math.Max(100.0, sheetW * 0.06);
				}
			}
			else if (FindEntry(zip, "Model2D/content.xml") is { } modelEntry)
			{
				var mDoc = LoadXml(modelEntry);
				var segs = ExtractSceneSegments(mDoc.Root?.Element("Shapes"), blocksByName, decodedShapes);
				foreach (var seg in segs)
					EmitSegment(drawing, seg, 0, 0);
			}
			else
			{
				// Fallback: emit all decoded shapes directly
				foreach (var list in decodedShapes.Values)
					foreach (var seg in list)
						EmitSegment(drawing, seg, 0, 0);
			}

			drawing.RecalculateBounds();
			return drawing;
		}
		catch (Exception)
		{
			return drawing;
		}
	}

	private static List<LxdsSeg> ExtractSceneSegments(
		XElement? shapesEl,
		Dictionary<string, List<int>> blocksByName,
		Dictionary<int, List<LxdsSeg>> decodedShapes)
	{
		var result = new List<LxdsSeg>();
		if (shapesEl is null) return result;

		foreach (var sEl in shapesEl.Elements())
		{
			string cls = sEl.Name.LocalName;
			if (cls.Equals("Insert", StringComparison.OrdinalIgnoreCase))
			{
				string blockName = (string?)sEl.Element("BlockName") ?? string.Empty;
				var insPt = sEl.Element("InsertPoint");
				double ix = ParseDouble((string?)insPt?.Attribute("X"), 0);
				double iy = ParseDouble((string?)insPt?.Attribute("Y"), 0);
				double sx = ParseDouble((string?)sEl.Element("XScale"), 1.0);
				double sy = ParseDouble((string?)sEl.Element("YScale"), 1.0);
				double angRad = ParseDouble((string?)sEl.Element("Angle"), 0.0);

				if (blocksByName.TryGetValue(blockName, out var handles))
				{
					foreach (int sh in handles)
					{
						if (!decodedShapes.TryGetValue(sh, out var list)) continue;
						foreach (var seg in list)
							result.Add(TransformInsert(seg, ix, iy, sx, sy, angRad));
					}
				}
			}
			else
			{
				int handle = ParseInt((string?)sEl.Attribute("Handle"), -1);
				if (handle >= 0 && decodedShapes.TryGetValue(handle, out var list))
					result.AddRange(list);
			}
		}

		return result;
	}

	private static void AddSheetOutline(Drawing2D drawing, double x, double y, double w, double h)
	{
		var pts = new Point2[]
		{
			new(x, y),
			new(x + w, y),
			new(x + w, y + h),
			new(x, y + h),
		};
		drawing.Layers.Add("SHEET");
		drawing.Primitives.Add(new PolylinePrimitive(SheetFrameColor, "SHEET", pts, closed: true));
	}

	private static void EmitSegment(Drawing2D drawing, LxdsSeg seg, double ox, double oy)
	{
		drawing.Layers.Add(seg.Layer);
		var color = seg.Layer switch
		{
			"ENGRAVE" => EngraveColor,
			"BEND" => BendColor,
			_ => CutColor,
		};

		switch (seg.Kind)
		{
			case SegKind.Line:
			{
				var a = new Point2(seg.X + ox, seg.Y + oy);
				var b = new Point2(seg.X2 + ox, seg.Y2 + oy);
				double len = double.Hypot(b.X - a.X, b.Y - a.Y);
				if (len <= 1e-6) return;
				drawing.Primitives.Add(new PolylinePrimitive(color, seg.Layer, [a, b], closed: false));
				drawing.Curves.Add(new DrawingCurve
				{
					Shape = CurveShape.Line,
					Points = [a, b],
					Closed = false,
					Length = len,
					Layer = seg.Layer,
				});
				break;
			}
			case SegKind.Circle:
			{
				const int steps = 48;
				var center = new Point2(seg.X + ox, seg.Y + oy);
				var pts = new Point2[steps];
				for (int i = 0; i < steps; i++)
				{
					double a = (2.0 * Math.PI * i) / steps;
					pts[i] = new Point2(center.X + seg.Radius * Math.Cos(a), center.Y + seg.Radius * Math.Sin(a));
				}
				drawing.Primitives.Add(new PolylinePrimitive(color, seg.Layer, pts, closed: true));
				drawing.Curves.Add(new DrawingCurve
				{
					Shape = CurveShape.Arc,
					Points = pts,
					Closed = true,
					Center = center,
					Radius = seg.Radius,
					Length = 2.0 * Math.PI * seg.Radius,
					Layer = seg.Layer,
				});
				break;
			}
			case SegKind.Arc:
			{
				double sweepRad = seg.SweepDeg * Math.PI / 180.0;
				int steps = Math.Clamp((int)Math.Ceiling(Math.Abs(seg.SweepDeg) / 7.5), 4, 48);
				var center = new Point2(seg.X + ox, seg.Y + oy);
				var pts = new Point2[steps + 1];
				double startRad = seg.StartDeg * Math.PI / 180.0;
				for (int i = 0; i <= steps; i++)
				{
					double a = startRad + sweepRad * i / steps;
					pts[i] = new Point2(center.X + seg.Radius * Math.Cos(a), center.Y + seg.Radius * Math.Sin(a));
				}
				drawing.Primitives.Add(new PolylinePrimitive(color, seg.Layer, pts, closed: false));
				drawing.Curves.Add(new DrawingCurve
				{
					Shape = CurveShape.Arc,
					Points = pts,
					Closed = false,
					Center = center,
					Radius = seg.Radius,
					Length = seg.Radius * Math.Abs(sweepRad),
					Layer = seg.Layer,
				});
				break;
			}
		}
	}

	private static (uint ChannelPort, bool Closed) ParseShapeMeta(byte[] data, int offset)
	{
		uint channel = 1;
		bool closed = true;
		if (offset < 0 || offset + 24 > data.Length || BitConverter.ToUInt32(data, offset) != MagicRecord)
			return (channel, closed);

		int recEnd = data.Length;
		for (int p = offset + 24; p + 4 <= data.Length; p += 4)
		{
			if (BitConverter.ToUInt32(data, p) == MagicRecord) { recEnd = p; break; }
		}

		for (int s = offset + 16; s + 20 <= recEnd; s += 4)
		{
			if (BitConverter.ToUInt32(data, s) != MagicSection) continue;
			if (BitConverter.ToUInt16(data, s + 16) != (ushort)'S') continue;
			int nameLen = BitConverter.ToUInt16(data, s + 18);
			if (nameLen <= 0 || nameLen > 32 || s + 20 + nameLen > recEnd) continue;
			string secName = Encoding.ASCII.GetString(data, s + 20, nameLen);
			int secLen = (int)BitConverter.ToUInt32(data, s + 8);
			int secEnd = recEnd;
			int eStart = ((s + 20 + nameLen + 3) / 4) * 4;
			for (int e = eStart; e + 4 <= recEnd; e += 4)
			{
				if (BitConverter.ToUInt32(data, e) == MagicSecEnd) { secEnd = e; break; }
			}
			int tagPadded = ((nameLen + 4 + 7) / 8) * 8;
			if (secName == "Curve" && secLen == 68 && secEnd - (s + 16 + 12) == 36)
				tagPadded = 12;
			int payload = s + 16 + tagPadded;
			int pLen = secEnd - payload;

			if (secName == "Shape" && pLen >= 36)
			{
				channel = BitConverter.ToUInt32(data, payload);
				closed = BitConverter.ToUInt32(data, payload + 32) != 0;
			}
			else if (secName == "Curve" && pLen >= 28)
			{
				closed = BitConverter.ToUInt32(data, payload + 8) != 0;
			}
		}

		return (channel, closed);
	}

	private static List<LxdsSeg> DecodeGeometryRecord(byte[] data, int offset, string layer, uint channel, bool metaClosed)
	{
		var list = new List<LxdsSeg>();
		if (offset < 0 || offset + 24 > data.Length || BitConverter.ToUInt32(data, offset) != MagicRecord)
			return list;

		int recEnd = data.Length;
		for (int p = offset + 24; p + 4 <= data.Length; p += 4)
		{
			if (BitConverter.ToUInt32(data, p) == MagicRecord) { recEnd = p; break; }
		}

		for (int s = offset + 16; s + 20 <= recEnd; s += 4)
		{
			if (BitConverter.ToUInt32(data, s) != MagicSection) continue;
			if (BitConverter.ToUInt16(data, s + 16) != (ushort)'S') continue;
			int nameLen = BitConverter.ToUInt16(data, s + 18);
			if (nameLen <= 0 || nameLen > 32 || s + 20 + nameLen > recEnd) continue;
			string secName = Encoding.ASCII.GetString(data, s + 20, nameLen);
			int tagPadded = ((nameLen + 4 + 7) / 8) * 8;
			int payload = s + 16 + tagPadded;

			if (secName == "Circle" && payload + 28 <= recEnd)
			{
				double cx = BitConverter.ToDouble(data, payload + 4);
				double cy = BitConverter.ToDouble(data, payload + 12);
				double r = Math.Abs(BitConverter.ToDouble(data, payload + 20));
				if (r > 1e-5)
					list.Add(new LxdsSeg(SegKind.Circle, layer, channel, cx, cy, Radius: r));
				return list;
			}

			if (secName == "LwPolyline" && payload + 16 <= recEnd)
			{
				uint polyFlags = BitConverter.ToUInt32(data, payload + 8);
				uint count = BitConverter.ToUInt32(data, payload + 12);
				if (count < 2 || count > 100_000) return list;
				var pts = new List<(double X, double Y, double Bulge)>((int)count);
				int cur = payload + 16;
				for (uint i = 0; i < count && cur + 32 <= recEnd; i++)
				{
					double x = BitConverter.ToDouble(data, cur + 4);
					double y = BitConverter.ToDouble(data, cur + 12);
					double bulge = BitConverter.ToDouble(data, cur + 20);
					pts.Add((x, y, bulge));
					cur += 32;
				}
				bool closed = metaClosed || polyFlags != 0;
				int segCount = closed ? pts.Count : pts.Count - 1;
				for (int i = 0; i < segCount; i++)
				{
					var a = pts[i];
					var b = pts[(i + 1) % pts.Count];
					double dx = b.X - a.X, dy = b.Y - a.Y;
					double chord = Math.Sqrt(dx * dx + dy * dy);
					if (chord <= 1e-6) continue;
					if (Math.Abs(a.Bulge) <= 1e-6)
					{
						list.Add(new LxdsSeg(SegKind.Line, layer, channel, a.X, a.Y, b.X, b.Y));
					}
					else
					{
						double sweepRad = 4.0 * Math.Atan(a.Bulge);
						double radius = chord / (2.0 * Math.Sin(Math.Abs(sweepRad) * 0.5));
						double mx = (a.X + b.X) * 0.5, my = (a.Y + b.Y) * 0.5;
						double nx = -dy / chord, ny = dx / chord;
						double distToCenter = (chord * 0.5) * (1.0 - a.Bulge * a.Bulge) / (2.0 * a.Bulge);
						double cx = mx + nx * distToCenter, cy = my + ny * distToCenter;
						double startDeg = Math.Atan2(a.Y - cy, a.X - cx) * 180.0 / Math.PI;
						if (startDeg < 0) startDeg += 360.0;
						double sweepDeg = sweepRad * 180.0 / Math.PI;
						list.Add(new LxdsSeg(SegKind.Arc, layer, channel, cx, cy, Radius: radius, StartDeg: startDeg, SweepDeg: sweepDeg));
					}
				}
				return list;
			}
		}

		return list;
	}

	private static LxdsSeg TransformInsert(LxdsSeg e, double ix, double iy, double sx, double sy, double angRad)
	{
		double cos = Math.Cos(angRad), sin = Math.Sin(angRad);
		(double X, double Y) Map(double lx, double ly)
		{
			double x1 = lx * sx, y1 = ly * sy;
			return (ix + x1 * cos - y1 * sin, iy + x1 * sin + y1 * cos);
		}

		double scaleAbs = Math.Abs(sx);
		bool mirrored = (sx * sy) < 0;
		double angDeg = angRad * 180.0 / Math.PI;

		if (e.Kind == SegKind.Line)
		{
			var a = Map(e.X, e.Y);
			var b = Map(e.X2, e.Y2);
			return e with { X = a.X, Y = a.Y, X2 = b.X, Y2 = b.Y };
		}
		if (e.Kind == SegKind.Circle)
		{
			var c = Map(e.X, e.Y);
			return e with { X = c.X, Y = c.Y, Radius = e.Radius * scaleAbs };
		}
		var ac = Map(e.X, e.Y);
		double start = mirrored ? (180.0 - e.StartDeg + angDeg) : (e.StartDeg + angDeg);
		double sweep = mirrored ? -e.SweepDeg : e.SweepDeg;
		start = ((start % 360.0) + 360.0) % 360.0;
		return e with { X = ac.X, Y = ac.Y, Radius = e.Radius * scaleAbs, StartDeg = start, SweepDeg = sweep };
	}

	private static LxdsSeg InversePortrait(LxdsSeg e, double portraitWidthSrcH)
	{
		(double X, double Y) Inv(double px, double py) => (py, portraitWidthSrcH - px);
		if (e.Kind == SegKind.Line)
		{
			var a = Inv(e.X, e.Y);
			var b = Inv(e.X2, e.Y2);
			return e with { X = a.X, Y = a.Y, X2 = b.X, Y2 = b.Y };
		}
		if (e.Kind == SegKind.Circle)
		{
			var c = Inv(e.X, e.Y);
			return e with { X = c.X, Y = c.Y };
		}
		var ac = Inv(e.X, e.Y);
		double start = ((90.0 - e.StartDeg - e.SweepDeg) % 360.0 + 360.0) % 360.0;
		return e with { X = ac.X, Y = ac.Y, StartDeg = start };
	}

	private static string MapChannelToLayer(uint channel, string? xmlLayer)
	{
		if (channel == 15) return "ENGRAVE";
		if (channel == 1) return "CUT";
		if (!string.IsNullOrWhiteSpace(xmlLayer))
		{
			string u = xmlLayer.Trim().ToUpperInvariant();
			if (u.Contains("ENGRAVE") || u.Contains("ГРАВ") || u.Contains("MARK")) return "ENGRAVE";
			if (u.Contains("BEND") || u.Contains("ГИБ")) return "BEND";
		}
		return "CUT";
	}

	private static ZipArchiveEntry? FindEntry(ZipArchive zip, string relativePath)
		=> zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').Equals(relativePath, StringComparison.OrdinalIgnoreCase));

	private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
	{
		using var s = entry.Open();
		using var ms = new MemoryStream();
		s.CopyTo(ms);
		return ms.ToArray();
	}

	private static XDocument LoadXml(ZipArchiveEntry entry)
	{
		using var s = entry.Open();
		return XDocument.Load(s);
	}

	private static int ParseInt(string? s, int def)
		=> int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;

	private static long ParseLong(string? s, long def)
		=> long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : def;

	private static double ParseDouble(string? s, double def)
		=> double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : def;
}
