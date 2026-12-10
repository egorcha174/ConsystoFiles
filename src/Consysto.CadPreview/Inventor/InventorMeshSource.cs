using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Consysto.CadPreview.Mesh;
using ICSharpCode.SharpZipLib.BZip2;
using ICSharpCode.SharpZipLib.Zip.Compression;
using OpenMcdf;
using ZstdSharp;

namespace Consysto.CadPreview.Inventor;

/// <summary>
/// Extracts 3D triangle meshes from Autodesk Inventor <c>.ipt</c> and <c>.iam</c> documents without Inventor:
/// <list type="bullet">
///   <item><description>From <c>CacheGraphics/OGSCache/OGS/DefaultScene/streams</c> (bzip2) when cached graphics are present (typically <c>.iam</c>).</description></item>
///   <item><description>From the Autodesk Shape Manager (ASM) binary SAB stream inside zstd-compressed <c>RSeStorage</c> (typically <c>.ipt</c>).</description></item>
/// </list>
/// </summary>
public static class InventorMeshSource
{
	private const float CentimetersToMillimeters = 10f;
	private const long MaximumStreamBytes = 128 * 1024 * 1024;
	private static readonly string[] SupportedExtensions = [".ipt", ".iam"];

	public static bool IsSupported(string? extension)
		=> extension is not null && SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

	public static Mesh3D Load(string path)
	{
		try
		{
			using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var root = RootStorage.Open(file);

			var ogsTriangles = TryReadOgsCache(root);
			if (ogsTriangles.Length >= 3)
				return new Mesh3D(ogsTriangles, MeshUp.Y) { Units = MeshUnits.StatedMillimeters };

			var sabTriangles = TryReadAsmSab(root);
			if (sabTriangles.Length >= 3)
				return new Mesh3D(sabTriangles, MeshUp.Y) { Units = MeshUnits.StatedMillimeters };

			return Mesh3D.Empty;
		}
		catch (Exception)
		{
			return Mesh3D.Empty;
		}
	}

	private static Vector3[] TryReadOgsCache(Storage root)
	{
		if (!root.TryOpenStorage("CacheGraphics", out var cacheGraphics)
			|| !cacheGraphics.TryOpenStorage("OGSCache", out var ogsCache)
			|| !ogsCache.TryOpenStorage("OGS", out var ogs)
			|| !ogs.TryOpenStorage("DefaultScene", out var scene)
			|| !scene.TryOpenStream("streams", out var stream))
			return [];

		using (stream)
		{
			if (stream.Length <= 0 || stream.Length > MaximumStreamBytes)
				return [];

			var compressed = new byte[stream.Length];
			stream.ReadExactly(compressed);
			using var ms = new MemoryStream(compressed, writable: false);
			using var bz2 = new BZip2InputStream(ms);
			using var decompressed = new MemoryStream();
			bz2.CopyTo(decompressed);
			return ParseOgsDefaultScene(decompressed.ToArray());
		}
	}

	private static Vector3[] ParseOgsDefaultScene(ReadOnlySpan<byte> data)
	{
		byte[]? meshBuf = null;
		byte[]? worldBuf = null;

		int pos = 0;
		while (pos + 12 <= data.Length)
		{
			int nameBytes = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
			pos += 4;
			if (nameBytes < 0 || pos + nameBytes + 8 > data.Length)
				break;

			string name = Encoding.Unicode.GetString(data.Slice(pos, nameBytes));
			pos += nameBytes;
			long dataLen = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos, 8));
			pos += 8;
			if (dataLen < 0 || pos + dataLen > data.Length)
				break;

			if (name == "stream_mesh_000")
				meshBuf = data.Slice(pos, (int)dataLen).ToArray();
			else if (name == "world")
				worldBuf = data.Slice(pos, (int)dataLen).ToArray();

			pos += (int)dataLen;
		}

		if (meshBuf is null || worldBuf is null)
			return [];

		var vbMap = new Dictionary<string, (int Offset, int ByteSize)>(StringComparer.Ordinal);
		var ibMap = new Dictionary<string, (int Offset, int ByteSize, string Effect)>(StringComparer.Ordinal);

		byte[] vbPattern = BuildUtf16Prefixed("VertexBuffer");
		byte[] ibPattern = BuildUtf16Prefixed("AIndexBuffer");
		byte[] riPattern = BuildUtf16Prefixed("RenderItem");
		byte[] dcPattern = BuildUtf16Prefixed("DiffuseColor");

		ReadOnlySpan<byte> world = worldBuf;

		// Collect VertexBuffer definitions
		int searchPos = 0;
		while (searchPos < world.Length)
		{
			int idx = world[searchPos..].IndexOf(vbPattern);
			if (idx < 0) break;
			int p = searchPos + idx;
			searchPos = p + vbPattern.Length;

			if (!TryReadU16CharPrefixed(world, ref p, out _)) continue;
			if (!TryReadU16CharPrefixed(world, ref p, out string vbId)) continue;
			if (p + 2 <= world.Length && world[p + 1] == 1)
			{
				p += 2;
				if (!TryReadU16CharPrefixed(world, ref p, out _)) continue; // VertexFormat
				if (!TryReadU16CharPrefixed(world, ref p, out _)) continue; // format id
				if (p + 20 <= world.Length)
				{
					int offset = BinaryPrimitives.ReadInt32LittleEndian(world.Slice(p + 8, 4));
					int byteSize = BinaryPrimitives.ReadInt32LittleEndian(world.Slice(p + 12, 4));
					vbMap[vbId] = (offset, byteSize);
				}
			}
		}

		// Collect AIndexBuffer definitions
		searchPos = 0;
		while (searchPos < world.Length)
		{
			int idx = world[searchPos..].IndexOf(ibPattern);
			if (idx < 0) break;
			int p = searchPos + idx;
			searchPos = p + ibPattern.Length;

			if (!TryReadU16CharPrefixed(world, ref p, out _)) continue;
			if (!TryReadU16CharPrefixed(world, ref p, out string ibId)) continue;
			if (p + 17 <= world.Length && world[p] == 0x00)
			{
				int offset = BinaryPrimitives.ReadInt32LittleEndian(world.Slice(p + 5, 4));
				int byteSize = BinaryPrimitives.ReadInt32LittleEndian(world.Slice(p + 9, 4));
				string effName = string.Empty;
				if (p + 18 < world.Length && world[p + 17] == 1)
				{
					int ep = p + 18;
					TryReadU16CharPrefixed(world, ref ep, out effName);
				}
				ibMap[ibId] = (offset, byteSize, effName);
			}
		}

		// Collect RenderItem positions
		var riPositions = new List<int>();
		searchPos = 0;
		while (searchPos < world.Length)
		{
			int idx = world[searchPos..].IndexOf(riPattern);
			if (idx < 0) break;
			riPositions.Add(searchPos + idx);
			searchPos += idx + riPattern.Length;
		}

		var triangles = new List<Vector3>(meshBuf.Length / 16);

		for (int r = 0; r < riPositions.Count; r++)
		{
			int start = riPositions[r];
			int end = r + 1 < riPositions.Count ? riPositions[r + 1] : world.Length;
			var chunk = world[start..end];
			if (chunk.Length < 24 + 64)
				continue;

			var mat = new Matrix4x4(
				BitConverter.ToSingle(chunk.Slice(24, 4)),
				BitConverter.ToSingle(chunk.Slice(28, 4)),
				BitConverter.ToSingle(chunk.Slice(32, 4)),
				BitConverter.ToSingle(chunk.Slice(36, 4)),
				BitConverter.ToSingle(chunk.Slice(40, 4)),
				BitConverter.ToSingle(chunk.Slice(44, 4)),
				BitConverter.ToSingle(chunk.Slice(48, 4)),
				BitConverter.ToSingle(chunk.Slice(52, 4)),
				BitConverter.ToSingle(chunk.Slice(56, 4)),
				BitConverter.ToSingle(chunk.Slice(60, 4)),
				BitConverter.ToSingle(chunk.Slice(64, 4)),
				BitConverter.ToSingle(chunk.Slice(68, 4)),
				BitConverter.ToSingle(chunk.Slice(72, 4)),
				BitConverter.ToSingle(chunk.Slice(76, 4)),
				BitConverter.ToSingle(chunk.Slice(80, 4)),
				BitConverter.ToSingle(chunk.Slice(84, 4)));

			int vbIdx = chunk.IndexOf(vbPattern);
			int ibIdx = chunk.IndexOf(ibPattern);
			if (vbIdx < 0 || ibIdx < 0)
				continue;

			int pVb = vbIdx;
			if (!TryReadU16CharPrefixed(chunk, ref pVb, out _) || !TryReadU16CharPrefixed(chunk, ref pVb, out string vbId))
				continue;

			int pIb = ibIdx;
			if (!TryReadU16CharPrefixed(chunk, ref pIb, out _) || !TryReadU16CharPrefixed(chunk, ref pIb, out string ibId))
				continue;

			if (!vbMap.TryGetValue(vbId, out var vb) || !ibMap.TryGetValue(ibId, out var ib))
				continue;

			if (!ib.Effect.Contains("Material", StringComparison.Ordinal))
				continue;

			if (vb.Offset < 0 || vb.ByteSize <= 0 || vb.Offset + vb.ByteSize > meshBuf.Length)
				continue;
			if (ib.Offset < 0 || ib.ByteSize <= 0 || ib.Offset + ib.ByteSize > meshBuf.Length)
				continue;

			int vertCount = vb.ByteSize / 32;
			if (vertCount <= 0)
				continue;

			// Determine 16-bit vs 32-bit index buffer
			bool use16Bit = false;
			if ((ib.ByteSize / 2) % 3 == 0)
			{
				use16Bit = true;
				int count16 = ib.ByteSize / 2;
				for (int k = 0; k < count16; k++)
				{
					ushort vi = BinaryPrimitives.ReadUInt16LittleEndian(meshBuf.AsSpan(ib.Offset + k * 2, 2));
					if (vi >= vertCount) { use16Bit = false; break; }
				}
			}

			int triIndices = use16Bit ? ib.ByteSize / 2 : ib.ByteSize / 4;
			for (int t = 0; t + 2 < triIndices; t += 3)
			{
				int i0, i1, i2;
				if (use16Bit)
				{
					i0 = BinaryPrimitives.ReadUInt16LittleEndian(meshBuf.AsSpan(ib.Offset + t * 2, 2));
					i1 = BinaryPrimitives.ReadUInt16LittleEndian(meshBuf.AsSpan(ib.Offset + (t + 1) * 2, 2));
					i2 = BinaryPrimitives.ReadUInt16LittleEndian(meshBuf.AsSpan(ib.Offset + (t + 2) * 2, 2));
				}
				else
				{
					i0 = (int)BinaryPrimitives.ReadUInt32LittleEndian(meshBuf.AsSpan(ib.Offset + t * 4, 4));
					i1 = (int)BinaryPrimitives.ReadUInt32LittleEndian(meshBuf.AsSpan(ib.Offset + (t + 1) * 4, 4));
					i2 = (int)BinaryPrimitives.ReadUInt32LittleEndian(meshBuf.AsSpan(ib.Offset + (t + 2) * 4, 4));
				}

				if ((uint)i0 >= (uint)vertCount || (uint)i1 >= (uint)vertCount || (uint)i2 >= (uint)vertCount)
					continue;

				triangles.Add(ReadTransformedVertex(meshBuf, vb.Offset + i0 * 32, mat));
				triangles.Add(ReadTransformedVertex(meshBuf, vb.Offset + i1 * 32, mat));
				triangles.Add(ReadTransformedVertex(meshBuf, vb.Offset + i2 * 32, mat));
			}
		}

		return triangles.ToArray();
	}

	private static Vector3 ReadTransformedVertex(byte[] meshBuf, int offset, in Matrix4x4 mat)
	{
		var p = new Vector3(
			BitConverter.ToSingle(meshBuf, offset),
			BitConverter.ToSingle(meshBuf, offset + 4),
			BitConverter.ToSingle(meshBuf, offset + 8));
		p = Vector3.Transform(p, mat);
		return p * CentimetersToMillimeters;
	}

	private static Vector3[] TryReadAsmSab(Storage root)
	{
		if (!root.TryOpenStorage("RSeStorage", out var rse))
			return [];

		ReadOnlySpan<byte> zstdMagic = [0x28, 0xB5, 0x2F, 0xFD];

		Vector3[] best = [];

		foreach (var entry in rse.EnumerateEntries())
		{
			if (!entry.Name.StartsWith('B'))
				continue;

			if (!rse.TryOpenStream(entry.Name, out var stream))
				continue;

			byte[] raw;
			using (stream)
			{
				if (stream.Length <= 18 || stream.Length > MaximumStreamBytes)
					continue;
				raw = new byte[stream.Length];
				stream.ReadExactly(raw);
			}

			byte[]? dec = TryDecompressRseStream(raw, zstdMagic);
			if (dec is null)
				continue;

			if (!AsmSabReader.ContainsSabHeader(dec))
				continue;

			var tris = AsmSabReader.ReadTriangles(dec);
			if (tris.Length > best.Length)
				best = tris;
		}

		return best;
	}

	private static byte[]? TryDecompressRseStream(byte[] raw, ReadOnlySpan<byte> zstdMagic)
	{
		// RSeStorage stream header: bytes 16..17 indicate compression (04 01 = zlib, 04 02 = zstd), payload at offset 18.
		int zOff = raw.AsSpan(0, Math.Min(raw.Length, 64)).IndexOf(zstdMagic);
		if (zOff >= 0)
		{
			try
			{
				using var ms = new MemoryStream(raw, zOff, raw.Length - zOff, writable: false);
				using var zstd = new DecompressionStream(ms);
				using var outMs = new MemoryStream();
				zstd.CopyTo(outMs);
				return outMs.ToArray();
			}
			catch (Exception)
			{
				return null;
			}
		}

		if (raw.Length > 20 && raw[18] == 0x78 && (raw[19] is 0x01 or 0x5E or 0x9C or 0xDA))
		{
			try
			{
				var inflater = new Inflater();
				inflater.SetInput(raw, 18, raw.Length - 18);
				using var outMs = new MemoryStream();
				var buf = new byte[65536];
				while (!inflater.IsFinished)
				{
					int n = inflater.Inflate(buf, 0, buf.Length);
					if (n > 0)
						outMs.Write(buf, 0, n);
					else if (inflater.IsNeedingInput || inflater.IsNeedingDictionary)
						break;
					if (outMs.Length > MaximumStreamBytes)
						return null;
				}
				return outMs.ToArray();
			}
			catch (Exception)
			{
				return null;
			}
		}

		return null;
	}

	private static byte[] BuildUtf16Prefixed(string text)
	{
		var bytes = new byte[4 + text.Length * 2];
		BinaryPrimitives.WriteInt32LittleEndian(bytes, text.Length);
		Encoding.Unicode.GetBytes(text, bytes.AsSpan(4));
		return bytes;
	}

	private static bool TryReadU16CharPrefixed(ReadOnlySpan<byte> buf, ref int pos, out string value)
	{
		value = string.Empty;
		if (pos + 4 > buf.Length)
			return false;

		int chars = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(pos, 4));
		if (chars < 0 || pos + 4 + chars * 2 > buf.Length)
			return false;

		value = Encoding.Unicode.GetString(buf.Slice(pos + 4, chars * 2));
		pos += 4 + chars * 2;
		return true;
	}
}
