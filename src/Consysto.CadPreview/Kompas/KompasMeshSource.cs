using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Consysto.CadPreview.Mesh;
using ICSharpCode.SharpZipLib.Zip.Compression;

namespace Consysto.CadPreview.Kompas;

/// <summary>
/// Extracts 3D triangle meshes directly from KOMPAS-3D <c>.m3d</c> (and <c>.a3d</c> when present)
/// documents by reading the cached C3D <c>MbGrid</c> tessellations inside zlib-compressed <c>Contents</c>.
/// </summary>
public static class KompasMeshSource
{
	private const long MaximumFileBytes = 512 * 1024 * 1024;
	private const int MaximumContentsBytes = 256 * 1024 * 1024;
	private static readonly string[] SupportedExtensions = [".m3d", ".a3d"];

	// Marker preceding (nVerts, 0) in serialized C3D MbGrid face records across KOMPAS versions.
	private static ReadOnlySpan<byte> GridArrayHeaderMarker =>
	[
		0x03, 0x00, 0x00, 0x00,
		0x00, 0x00, 0x00, 0x00,
		0x00, 0x00, 0x00, 0x00,
	];

	public static bool IsSupported(string? extension)
		=> extension is not null && SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

	public static Mesh3D Load(string path)
	{
		try
		{
			var file = new FileInfo(path);
			if (!file.Exists || file.Length > MaximumFileBytes)
				return Mesh3D.Empty;

			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

			var entry = archive.GetEntry("Contents");
			if (entry is null || entry.Length <= 2 || entry.Length > MaximumContentsBytes)
				return Mesh3D.Empty;

			var contents = new byte[entry.Length];
			using (var entryStream = entry.Open())
				entryStream.ReadExactly(contents);

			var triangles = ExtractFromContents(contents);
			if (triangles.Length < 3)
				return Mesh3D.Empty;

			return new Mesh3D(triangles, MeshUp.Z) { Units = MeshUnits.StatedMillimeters };
		}
		catch (Exception)
		{
			return Mesh3D.Empty;
		}
	}

	private static Vector3[] ExtractFromContents(byte[] contents)
	{
		var triangles = new List<Vector3>();
		var buffer = new byte[65536];
		int pos = 0;

		while (pos < contents.Length - 2)
		{
			byte b0 = contents[pos];
			byte b1 = contents[pos + 1];
			if (b0 == 0x78 && (b1 is 0x9C or 0x01 or 0xDA))
			{
				if (TryDecompressZlibChunk(contents, pos, buffer, out byte[] decompressed, out int consumed))
				{
					pos += consumed;
					if (decompressed.AsSpan().IndexOf(GridArrayHeaderMarker) >= 0)
						ExtractGridsFromChunk(decompressed, triangles);
					continue;
				}
			}

			pos++;
		}

		return triangles.ToArray();
	}

	private static bool TryDecompressZlibChunk(byte[] input, int offset, byte[] scratch, out byte[] output, out int consumed)
	{
		output = [];
		consumed = 0;

		var inflater = new Inflater();
		inflater.SetInput(input, offset, input.Length - offset);
		using var ms = new MemoryStream();

		try
		{
			while (!inflater.IsFinished)
			{
				int count = inflater.Inflate(scratch, 0, scratch.Length);
				if (count > 0)
				{
					ms.Write(scratch, 0, count);
				}
				else if (inflater.IsNeedingInput || inflater.IsNeedingDictionary)
				{
					return false;
				}

				if (ms.Length > MaximumContentsBytes)
					return false;
			}

			consumed = (int)inflater.TotalIn;
			if (consumed <= 0)
				return false;

			output = ms.ToArray();
			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}

	private static void ExtractGridsFromChunk(ReadOnlySpan<byte> data, List<Vector3> outTriangles)
	{
		int searchStart = 0;
		while (searchStart < data.Length)
		{
			int rel = data[searchStart..].IndexOf(GridArrayHeaderMarker);
			if (rel < 0)
				break;

			int markerIdx = searchStart + rel;
			int p = markerIdx + GridArrayHeaderMarker.Length;
			if (p + 8 > data.Length)
				break;

			uint nVerts = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p, 4));
			uint z0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p + 4, 4));
			if (z0 != 0 || nVerts < 3 || nVerts > 500_000 || (long)p + 8 + (long)nVerts * 12 + 8 > data.Length)
			{
				searchStart = markerIdx + 4;
				continue;
			}

			int vp = p + 8;
			int np = vp + (int)nVerts * 12;
			uint nNrms = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(np, 4));
			uint z1 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(np + 4, 4));
			if (z1 != 0 || nNrms > 500_000 || (long)np + 8 + (long)nNrms * 12 + 8 > data.Length)
			{
				searchStart = markerIdx + 4;
				continue;
			}

			int tp = np + 8 + (int)nNrms * 12;
			uint nTris = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(tp, 4));
			uint z2 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(tp + 4, 4));
			if (z2 != 0 || nTris == 0 || nTris > 1_000_000 || (long)tp + 8 + (long)nTris * 12 > data.Length)
			{
				searchStart = markerIdx + 4;
				continue;
			}

			int ip = tp + 8;
			bool valid = true;
			for (int k = 0; k < (int)nTris; k++)
			{
				int off = ip + k * 12;
				uint i0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off, 4));
				uint i1 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off + 4, 4));
				uint i2 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off + 8, 4));
				if (i0 >= nVerts || i1 >= nVerts || i2 >= nVerts)
				{
					valid = false;
					break;
				}
			}

			if (!valid)
			{
				searchStart = markerIdx + 4;
				continue;
			}

			var verts = new Vector3[nVerts];
			for (int k = 0; k < (int)nVerts; k++)
			{
				int off = vp + k * 12;
				float x = BitConverter.ToSingle(data.Slice(off, 4));
				float y = BitConverter.ToSingle(data.Slice(off + 4, 4));
				float z = BitConverter.ToSingle(data.Slice(off + 8, 4));
				if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
				{
					valid = false;
					break;
				}
				verts[k] = new Vector3(x, y, z);
			}

			if (!valid)
			{
				searchStart = markerIdx + 4;
				continue;
			}

			for (int k = 0; k < (int)nTris; k++)
			{
				int off = ip + k * 12;
				uint i0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off, 4));
				uint i1 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off + 4, 4));
				uint i2 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off + 8, 4));
				outTriangles.Add(verts[i0]);
				outTriangles.Add(verts[i1]);
				outTriangles.Add(verts[i2]);
			}

			searchStart = ip + (int)nTris * 12;
		}
	}
}
