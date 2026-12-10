using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Consysto.CadPreview.Inventor;

/// <summary>
/// Parses Autodesk Shape Manager (ASM) binary SAB streams inside Inventor <c>.ipt</c> documents
/// and tessellates planar (with holes) and cylindrical/conical B-Rep faces into a triangle soup.
/// </summary>
internal static class AsmSabReader
{
	private const float CentimetersToMillimeters = 10f;

	private enum TokenKind : byte
	{
		Str,
		Sub,
		Ptr,
		Int,
		Double,
		Vec3,
		FlagTrue,
		FlagFalse,
		Other,
	}

	private readonly record struct Token(
		TokenKind Kind,
		string? Text = null,
		int IntValue = 0,
		double DoubleValue = 0,
		Vector3d VecValue = default);

	private readonly record struct Vector3d(double X, double Y, double Z)
	{
		public static Vector3d operator +(Vector3d a, Vector3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
		public static Vector3d operator -(Vector3d a, Vector3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
		public static Vector3d operator *(Vector3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);
		public static double Dot(Vector3d a, Vector3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
		public static Vector3d Cross(Vector3d a, Vector3d b) => new(
			a.Y * b.Z - a.Z * b.Y,
			a.Z * b.X - a.X * b.Z,
			a.X * b.Y - a.Y * b.X);
		public double Length() => Math.Sqrt(Dot(this, this));
		public Vector3d Normalize()
		{
			double len = Length();
			return len > 1e-12 ? new(X / len, Y / len, Z / len) : new(0, 0, 1);
		}
		public Vector3 ToSingleMm() => new((float)(X * CentimetersToMillimeters), (float)(Y * CentimetersToMillimeters), (float)(Z * CentimetersToMillimeters));
	}

	private readonly record struct Vector2d(double X, double Y);

	public static bool ContainsSabHeader(ReadOnlySpan<byte> data)
		=> FindSabStart(data) >= 0;

	public static Vector3[] ReadTriangles(ReadOnlySpan<byte> data)
	{
		int start = FindSabStart(data);
		if (start < 0)
			return [];

		var records = ParseRecords(data[start..]);
		if (records.Count == 0)
			return [];

		var triangles = new List<Vector3>(records.Count * 2);

		for (int i = 0; i < records.Count; i++)
		{
			var rec = records[i];
			if (rec.Count == 0 || rec[0].Text != "body")
				continue;

			int lumpPtr = GetPtr(rec, 4);
			var seenLumps = new HashSet<int>();
			while (lumpPtr > 0 && lumpPtr < records.Count && seenLumps.Add(lumpPtr))
			{
				var lump = records[lumpPtr];
				int shellPtr = GetPtr(lump, 5);
				var seenShells = new HashSet<int>();
				while (shellPtr > 0 && shellPtr < records.Count && seenShells.Add(shellPtr))
				{
					var shell = records[shellPtr];
					int facePtr = GetPtr(shell, 6);
					var seenFaces = new HashSet<int>();
					while (facePtr > 0 && facePtr < records.Count && seenFaces.Add(facePtr))
					{
						var face = records[facePtr];
						TessellateFace(records, face, triangles);
						facePtr = GetPtr(face, 4);
					}
					shellPtr = GetPtr(shell, 4);
				}
				lumpPtr = GetPtr(lump, 4);
			}
		}

		return triangles.ToArray();
	}

	private static int FindSabStart(ReadOnlySpan<byte> data)
	{
		ReadOnlySpan<byte> marker = [0x0d, 0x09, (byte)'a', (byte)'s', (byte)'m', (byte)'h', (byte)'e', (byte)'a', (byte)'d', (byte)'e', (byte)'r'];
		return data.IndexOf(marker);
	}

	private static List<List<Token>> ParseRecords(ReadOnlySpan<byte> data)
	{
		var records = new List<List<Token>>(4096);
		int p = 0;

		while (p < data.Length)
		{
			byte startTag = data[p];
				if (startTag is not (0x0d or 0x0e))
				break;

			var tokens = new List<Token>(12);
			while (p < data.Length)
			{
				byte t = data[p++];
				if (t == 0x11)
					break;

				switch (t)
				{
					case 0x0d or 0x0e or 0x07:
						if (p >= data.Length) { p = data.Length; break; }
						int slen = data[p++];
						if (p + slen > data.Length) { p = data.Length; break; }
						string s = Encoding.ASCII.GetString(data.Slice(p, slen));
						p += slen;
						tokens.Add(new Token(t == 0x0e ? TokenKind.Sub : TokenKind.Str, Text: s));
						break;

					case 0x0c:
						if (p + 4 > data.Length) { p = data.Length; break; }
						tokens.Add(new Token(TokenKind.Ptr, IntValue: BinaryPrimitives.ReadInt32LittleEndian(data.Slice(p, 4))));
						p += 4;
						break;

					case 0x04 or 0x05 or 0x15:
						if (p + 4 > data.Length) { p = data.Length; break; }
						tokens.Add(new Token(TokenKind.Int, IntValue: BinaryPrimitives.ReadInt32LittleEndian(data.Slice(p, 4))));
						p += 4;
						break;

					case 0x06:
						if (p + 8 > data.Length) { p = data.Length; break; }
						tokens.Add(new Token(TokenKind.Double, DoubleValue: BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(p, 8))));
						p += 8;
						break;

					case 0x13 or 0x14:
						if (p + 24 > data.Length) { p = data.Length; break; }
						var v = new Vector3d(
							BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(p, 8)),
							BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(p + 8, 8)),
							BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(p + 16, 8)));
						p += 24;
						tokens.Add(new Token(TokenKind.Vec3, VecValue: v));
						break;

					case 0x0a:
						tokens.Add(new Token(TokenKind.FlagTrue));
						break;

					case 0x0b:
						tokens.Add(new Token(TokenKind.FlagFalse));
						break;

					case 0x0f or 0x10:
						tokens.Add(new Token(TokenKind.Other));
						break;

					case 0x02 or 0x03:
						if (p >= data.Length) { p = data.Length; break; }
						p++;
						tokens.Add(new Token(TokenKind.Other));
						break;

					default:
						// Stop cleanly on unknown trailing tokens
						return records;
				}
			}

			if (tokens.Count > 0 && tokens[0].Text == "End")
				break;

			records.Add(tokens);
		}

		return records;
	}

	private static int GetPtr(List<Token> rec, int index)
		=> (uint)index < (uint)rec.Count && rec[index].Kind == TokenKind.Ptr ? rec[index].IntValue : -1;

	private static Vector3d? GetVertexPos(List<List<Token>> records, int vertexPtr)
	{
		if (vertexPtr <= 0 || vertexPtr >= records.Count)
			return null;

		var vr = records[vertexPtr];
		for (int i = vr.Count - 1; i >= 0; i--)
		{
			if (vr[i].Kind == TokenKind.Ptr)
			{
				int ptPtr = vr[i].IntValue;
				if (ptPtr > 0 && ptPtr < records.Count)
				{
					var pt = records[ptPtr];
					if (pt.Count > 4 && pt[0].Text == "point" && pt[4].Kind == TokenKind.Vec3)
						return pt[4].VecValue;
				}
			}
		}

		return null;
	}

	private static void TessellateFace(List<List<Token>> records, List<Token> face, List<Vector3> outTriangles)
	{
		int surfPtr = GetPtr(face, 8);
		if (surfPtr <= 0 || surfPtr >= records.Count)
			return;

		var surf = records[surfPtr];
		if (surf.Count == 0)
			return;

		string? surfType = surf[0].Text;
		if (surfType == "plane")
			TessellatePlaneFace(records, face, surf, outTriangles);
		else if (surfType == "cone")
			TessellateConeFace(records, face, surf, outTriangles);
	}

	private static List<List<Vector3d>> CollectFaceLoops(List<List<Token>> records, List<Token> face, int arcSteps)
	{
		var loops = new List<List<Vector3d>>();
		int loopPtr = GetPtr(face, 5);
		var seenLoops = new HashSet<int>();

		while (loopPtr > 0 && loopPtr < records.Count && seenLoops.Add(loopPtr))
		{
			var loop = records[loopPtr];
			int coPtr = GetPtr(loop, 5);
			var seenCo = new HashSet<int>();
			var poly = new List<Vector3d>();

			while (coPtr > 0 && coPtr < records.Count && seenCo.Add(coPtr))
			{
				var co = records[coPtr];
				int edgePtr = GetPtr(co, 7);
				bool revCo = co.Count > 8 && co[8].Kind == TokenKind.FlagFalse;

				if (edgePtr > 0 && edgePtr < records.Count)
				{
					var edge = records[edgePtr];
					bool revEdge = edge.Count > 10 && edge[10].Kind == TokenKind.FlagFalse;
					bool flip = revCo ^ revEdge;

					int vp1 = GetPtr(edge, 4);
					double t1 = edge.Count > 5 ? edge[5].DoubleValue : 0;
					int vp2 = GetPtr(edge, 6);
					double t2 = edge.Count > 7 ? edge[7].DoubleValue : 0;
					int crvPtr = GetPtr(edge, 9);

					var crv = crvPtr > 0 && crvPtr < records.Count ? records[crvPtr] : null;
					if (crv is { Count: > 8 } && crv[0].Text == "ellipse")
					{
						SampleEllipse(crv, t1, t2, flip, arcSteps, poly);
					}
					else
					{
						var p1 = GetVertexPos(records, vp1);
						var p2 = GetVertexPos(records, vp2);
						var chosen = flip ? p2 : p1;
						if (chosen is { } pt)
							poly.Add(pt);
					}
				}

				coPtr = GetPtr(co, 4);
			}

			if (poly.Count >= 3)
				loops.Add(poly);

			loopPtr = GetPtr(loop, 4);
		}

		return loops;
	}

	private static void SampleEllipse(List<Token> curve, double t0, double t1, bool reverse, int steps, List<Vector3d> dst)
	{
		var center = curve[5].VecValue;
		var normal = curve[6].VecValue.Normalize();
		var major = curve[7].VecValue;
		double ratio = curve[8].DoubleValue;
		var minor = Vector3d.Cross(normal, major) * ratio;

		if (t1 < t0 - 1e-9)
			t1 += 2.0 * Math.PI;

		for (int i = 0; i < steps; i++)
		{
			double u = (double)i / steps;
			if (reverse)
				u = 1.0 - u;
			double t = t0 + (t1 - t0) * u;
			dst.Add(center + major * Math.Cos(t) + minor * Math.Sin(t));
		}
	}

	private static void TessellatePlaneFace(List<List<Token>> records, List<Token> face, List<Token> surf, List<Vector3> outTriangles)
	{
		if (surf.Count < 8)
			return;

		var origin = surf[5].VecValue;
		var normal = surf[6].VecValue.Normalize();
		bool senseRev = face.Count > 9 && face[9].Kind == TokenKind.FlagFalse;
		if (senseRev)
			normal *= -1.0;

		var uAxis = surf[7].VecValue.Normalize();
		var vAxis = Vector3d.Cross(normal, uAxis);

		var loops = CollectFaceLoops(records, face, arcSteps: 16);
		if (loops.Count == 0)
			return;

		var projected = new List<(double AbsArea, List<Vector2d> P2, List<Vector3d> P3)>(loops.Count);
		foreach (var poly in loops)
		{
			var p2 = new List<Vector2d>(poly.Count);
			foreach (var pt in poly)
			{
				var d = pt - origin;
				p2.Add(new Vector2d(Vector3d.Dot(d, uAxis), Vector3d.Dot(d, vAxis)));
			}

			Deduplicate(p2, poly, out var dp2, out var dp3);
			if (dp2.Count >= 3)
				projected.Add((Math.Abs(SignedArea(dp2)), dp2, dp3));
		}

		if (projected.Count == 0)
			return;

		projected.Sort((a, b) => b.AbsArea.CompareTo(a.AbsArea));
		var outer2 = projected[0].P2;
		var outer3 = projected[0].P3;

		if (projected.Count > 1)
			MergeHoles(outer2, outer3, projected.Skip(1).Select(x => (x.P2, x.P3)).ToList());

		var tris = EarClip(outer2);
		if (tris.Count == 0)
			return;

		var (i0, i1, i2) = tris[0];
		var fn = Vector3d.Cross(outer3[i1] - outer3[i0], outer3[i2] - outer3[i0]);
		bool flipWinding = Vector3d.Dot(fn, normal) < 0;

		foreach (var (a, b, c) in tris)
		{
			outTriangles.Add(outer3[a].ToSingleMm());
			if (flipWinding)
			{
				outTriangles.Add(outer3[c].ToSingleMm());
				outTriangles.Add(outer3[b].ToSingleMm());
			}
			else
			{
				outTriangles.Add(outer3[b].ToSingleMm());
				outTriangles.Add(outer3[c].ToSingleMm());
			}
		}
	}

	private static void TessellateConeFace(List<List<Token>> records, List<Token> face, List<Token> surf, List<Vector3> outTriangles)
	{
		if (surf.Count < 13)
			return;

		var origin = surf[5].VecValue;
		var axis = surf[6].VecValue.Normalize();
		var major = surf[7].VecValue;
		double ratio = surf[8].DoubleValue;
		var minor = Vector3d.Cross(axis, major) * ratio;
		var majN = major.Normalize();
		var minN = minor.Normalize();
		double sinHa = surf[11].DoubleValue;
		double cosHa = surf[12].DoubleValue;
		double slope = Math.Abs(cosHa) > 1e-9 ? sinHa / cosHa : 0.0;
		bool senseRev = face.Count > 9 && face[9].Kind == TokenKind.FlagFalse;

		var loops = CollectFaceLoops(records, face, arcSteps: 24);
		if (loops.Count == 0)
			return;

		Vector2d ToUv(Vector3d p)
		{
			var d = p - origin;
			double v = Vector3d.Dot(d, axis);
			var rad = d - axis * v;
			double u = Math.Atan2(Vector3d.Dot(rad, minN), Vector3d.Dot(rad, majN));
			return new Vector2d(u, v);
		}

		Vector3d EvalNormal(double u)
		{
			var radialDir = majN * Math.Cos(u) + minN * Math.Sin(u);
			var n = (radialDir * cosHa - axis * sinHa).Normalize();
			return senseRev ? n * -1.0 : n;
		}

		// Full cylinder / hole (2 closed loops)
		if (loops.Count == 2 && loops[0].Count >= 12 && loops[1].Count >= 12)
		{
			double v0 = loops[0].Average(p => ToUv(p).Y);
			double v1 = loops[1].Average(p => ToUv(p).Y);
			const int steps = 24;

			var ring0 = new Vector3[steps];
			var ring1 = new Vector3[steps];
			double r0 = 1.0 + v0 * slope;
			double r1 = 1.0 + v1 * slope;

			for (int i = 0; i < steps; i++)
			{
				double u = (2.0 * Math.PI * i) / steps;
				var dir = major * Math.Cos(u) + minor * Math.Sin(u);
				ring0[i] = (origin + axis * v0 + dir * r0).ToSingleMm();
				ring1[i] = (origin + axis * v1 + dir * r1).ToSingleMm();
			}

			bool flip = (v1 > v0) ^ senseRev;
			for (int i = 0; i < steps; i++)
			{
				int ni = (i + 1) % steps;
				if (flip)
				{
					outTriangles.Add(ring0[i]); outTriangles.Add(ring0[ni]); outTriangles.Add(ring1[ni]);
					outTriangles.Add(ring0[i]); outTriangles.Add(ring1[ni]); outTriangles.Add(ring1[i]);
				}
				else
				{
					outTriangles.Add(ring0[i]); outTriangles.Add(ring1[ni]); outTriangles.Add(ring0[ni]);
					outTriangles.Add(ring0[i]); outTriangles.Add(ring1[i]); outTriangles.Add(ring1[ni]);
				}
			}

			return;
		}

		// Partial cylinder / fillet (1 loop unwrapped into UV)
		var poly = loops[0];
		var uvs = new List<Vector2d>(poly.Count);
		var firstUv = ToUv(poly[0]);
		uvs.Add(firstUv);
		for (int i = 1; i < poly.Count; i++)
		{
			var uv = ToUv(poly[i]);
			double prevU = uvs[^1].X;
			double u = uv.X;
			while (u - prevU > Math.PI) u -= 2.0 * Math.PI;
			while (u - prevU < -Math.PI) u += 2.0 * Math.PI;
			uvs.Add(new Vector2d(u, uv.Y));
		}

		Deduplicate(uvs, poly, out var uv2, out var poly3);
		if (uv2.Count < 3)
			return;

		var tris = EarClip(uv2);
		if (tris.Count == 0)
			return;

		var (t0, t1, t2) = tris[0];
		var fn = Vector3d.Cross(poly3[t1] - poly3[t0], poly3[t2] - poly3[t0]);
		bool flipWinding = Vector3d.Dot(fn, EvalNormal(uv2[t0].X)) < 0;

		foreach (var (a, b, c) in tris)
		{
			outTriangles.Add(poly3[a].ToSingleMm());
			if (flipWinding)
			{
				outTriangles.Add(poly3[c].ToSingleMm());
				outTriangles.Add(poly3[b].ToSingleMm());
			}
			else
			{
				outTriangles.Add(poly3[b].ToSingleMm());
				outTriangles.Add(poly3[c].ToSingleMm());
			}
		}
	}

	private static double SignedArea(List<Vector2d> pts)
	{
		double sum = 0;
		for (int i = 0; i < pts.Count; i++)
		{
			var a = pts[i];
			var b = pts[(i + 1) % pts.Count];
			sum += a.X * b.Y - b.X * a.Y;
		}
		return 0.5 * sum;
	}

	private static void Deduplicate(List<Vector2d> p2, List<Vector3d> p3, out List<Vector2d> out2, out List<Vector3d> out3)
	{
		out2 = new List<Vector2d>(p2.Count);
		out3 = new List<Vector3d>(p3.Count);
		const double eps = 1e-7;
		for (int i = 0; i < p2.Count; i++)
		{
			if (out2.Count == 0 || Math.Sqrt((p2[i].X - out2[^1].X) * (p2[i].X - out2[^1].X) + (p2[i].Y - out2[^1].Y) * (p2[i].Y - out2[^1].Y)) > eps)
			{
				out2.Add(p2[i]);
				out3.Add(p3[i]);
			}
		}
		if (out2.Count > 1 && Math.Sqrt((out2[0].X - out2[^1].X) * (out2[0].X - out2[^1].X) + (out2[0].Y - out2[^1].Y) * (out2[0].Y - out2[^1].Y)) <= eps)
		{
			out2.RemoveAt(out2.Count - 1);
			out3.RemoveAt(out3.Count - 1);
		}
	}

	private static void MergeHoles(List<Vector2d> outer2, List<Vector3d> outer3, List<(List<Vector2d> H2, List<Vector3d> H3)> holes)
	{
		if (SignedArea(outer2) < 0)
		{
			outer2.Reverse();
			outer3.Reverse();
		}

		var sorted = new List<(double MaxX, List<Vector2d> H2, List<Vector3d> H3)>(holes.Count);
		foreach (var (h2, h3) in holes)
		{
			if (h2.Count < 3) continue;
			if (SignedArea(h2) > 0)
			{
				h2.Reverse();
				h3.Reverse();
			}
			double maxX = h2.Max(p => p.X);
			sorted.Add((maxX, h2, h3));
		}
		sorted.Sort((a, b) => b.MaxX.CompareTo(a.MaxX));

		static double Ccw(Vector2d a, Vector2d b, Vector2d c)
			=> (c.Y - a.Y) * (b.X - a.X) - (b.Y - a.Y) * (c.X - a.X);

		static bool SegsIntersect(Vector2d a1, Vector2d a2, Vector2d b1, Vector2d b2)
		{
			double d1 = Ccw(b1, b2, a1), d2 = Ccw(b1, b2, a2);
			double d3 = Ccw(a1, a2, b1), d4 = Ccw(a1, a2, b2);
			return ((d1 > 1e-9 && d2 < -1e-9) || (d1 < -1e-9 && d2 > 1e-9))
				&& ((d3 > 1e-9 && d4 < -1e-9) || (d3 < -1e-9 && d4 > 1e-9));
		}

		foreach (var (_, h2, h3) in sorted)
		{
			int mIdx = 0;
			for (int i = 1; i < h2.Count; i++)
				if (h2[i].X > h2[mIdx].X) mIdx = i;

			var m = h2[mIdx];
			int nOut = outer2.Count;

			var candidates = Enumerable.Range(0, nOut)
				.OrderBy(i => outer2[i].X >= m.X - 1e-6 ? 0 : 1)
				.ThenBy(i => (outer2[i].X - m.X) * (outer2[i].X - m.X) + (outer2[i].Y - m.Y) * (outer2[i].Y - m.Y))
				.ToList();

			int pIdx = candidates[0];
			foreach (int ci in candidates)
			{
				var p = outer2[ci];
				if (Math.Abs(p.X - m.X) < 1e-9 && Math.Abs(p.Y - m.Y) < 1e-9)
					continue;

				bool bad = false;
				for (int j = 0; j < nOut; j++)
				{
					if (j == ci || (j + 1) % nOut == ci) continue;
					if (SegsIntersect(m, p, outer2[j], outer2[(j + 1) % nOut])) { bad = true; break; }
				}
				if (!bad)
				{
					for (int j = 0; j < h2.Count; j++)
					{
						if (j == mIdx || (j + 1) % h2.Count == mIdx) continue;
						if (SegsIntersect(m, p, h2[j], h2[(j + 1) % h2.Count])) { bad = true; break; }
					}
				}
				if (!bad)
				{
					pIdx = ci;
					break;
				}
			}

			var insert2 = new List<Vector2d>(h2.Count + 2);
			var insert3 = new List<Vector3d>(h3.Count + 2);
			for (int i = 0; i < h2.Count; i++)
			{
				int idx = (mIdx + i) % h2.Count;
				insert2.Add(h2[idx]);
				insert3.Add(h3[idx]);
			}
			insert2.Add(h2[mIdx]);
			insert3.Add(h3[mIdx]);
			insert2.Add(outer2[pIdx]);
			insert3.Add(outer3[pIdx]);

			outer2.InsertRange(pIdx + 1, insert2);
			outer3.InsertRange(pIdx + 1, insert3);
		}
	}

	private static List<(int A, int B, int C)> EarClip(List<Vector2d> pts)
	{
		int n = pts.Count;
		var tris = new List<(int, int, int)>(Math.Max(0, n - 2));
		if (n < 3) return tris;

		var idxs = new List<int>(n);
		for (int i = 0; i < n; i++) idxs.Add(i);
		if (SignedArea(pts) < 0)
			idxs.Reverse();

		static double Cross2(Vector2d o, Vector2d a, Vector2d b)
			=> (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

		static bool InTri(Vector2d p, Vector2d a, Vector2d b, Vector2d c)
			=> Cross2(a, b, p) >= -1e-8 && Cross2(b, c, p) >= -1e-8 && Cross2(c, a, p) >= -1e-8;

		static bool SamePt(Vector2d a, Vector2d b)
			=> Math.Abs(a.X - b.X) < 1e-8 && Math.Abs(a.Y - b.Y) < 1e-8;

		int guard = 0;
		int maxGuard = n * n;
		while (idxs.Count > 3 && guard < maxGuard)
		{
			guard++;
			bool clipped = false;
			int m = idxs.Count;
			for (int i = 0; i < m; i++)
			{
				int i0 = idxs[(i - 1 + m) % m];
				int i1 = idxs[i];
				int i2 = idxs[(i + 1) % m];
				var a = pts[i0];
				var b = pts[i1];
				var c = pts[i2];
				if (Cross2(a, b, c) <= 1e-9)
					continue;

				bool hasInside = false;
				for (int j = 0; j < m; j++)
				{
					int ij = idxs[j];
					if (ij == i0 || ij == i1 || ij == i2) continue;
					var q = pts[ij];
					if (SamePt(q, a) || SamePt(q, b) || SamePt(q, c)) continue;
					if (InTri(q, a, b, c)) { hasInside = true; break; }
				}

				if (!hasInside)
				{
					tris.Add((i0, i1, i2));
					idxs.RemoveAt(i);
					clipped = true;
					break;
				}
			}

			if (!clipped)
			{
				for (int i = 0; i < idxs.Count; i++)
				{
					int i0 = idxs[(i - 1 + idxs.Count) % idxs.Count];
					int i1 = idxs[i];
					int i2 = idxs[(i + 1) % idxs.Count];
					if (Cross2(pts[i0], pts[i1], pts[i2]) > 0)
					{
						tris.Add((i0, i1, i2));
						idxs.RemoveAt(i);
						clipped = true;
						break;
					}
				}
				if (!clipped)
					break;
			}
		}

		if (idxs.Count == 3)
			tris.Add((idxs[0], idxs[1], idxs[2]));

		return tris;
	}
}
