using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Consysto.CadPreview.Mesh;

namespace Consysto.CadPreview.SolidWorks;

/// <summary>
/// Extracts 3D triangle meshes directly from SolidWorks <c>.sldprt</c> and <c>.sldasm</c> documents
/// by reading the cached <c>DisplayLists</c> triangle strips inside CRC-validated deflate blocks,
/// with no external SolidWorks or helper process required.
/// </summary>
public static class SolidWorksMeshSource
{
	private const float MetersToMillimeters = 1000f;
	private const long MaximumFileBytes = 512 * 1024 * 1024;
	private const int MaximumBlockBytes = 32 * 1024 * 1024;
	private const int BlockHeaderBytes = 26;

	private static readonly string[] SupportedExtensions = [".sldprt", ".sldasm"];

	private static ReadOnlySpan<byte> BlockMarker => [0x14, 0x00, 0x06, 0x00, 0x08, 0x00];
	private static ReadOnlySpan<byte> Float3ArrayMarker => [0x0C, 0x00, 0x00, 0x00, 0x64, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00];
	private static ReadOnlySpan<byte> StripLengthMarker => [0x04, 0x00, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00];

	public static bool IsSupported(string? extension)
		=> extension is not null && SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

	public static Mesh3D Load(string path)
	{
		try
		{
			var file = new FileInfo(path);
			if (!file.Exists || file.Length == 0 || file.Length > MaximumFileBytes)
				return Mesh3D.Empty;

			byte[] data;
			using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			{
				data = new byte[stream.Length];
				stream.ReadExactly(data);
			}

			var triangles = new List<Vector3>();
			int from = 0;

			while (from < data.Length)
			{
				int rel = data.AsSpan(from).IndexOf(BlockMarker);
				if (rel < 0)
					break;

				int start = from + rel;
				from = start + 1;

				if (start + BlockHeaderBytes > data.Length)
					continue;

				var header = data.AsSpan(start + 6);
				uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
				int compressedBytes = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
				int plainBytes = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
				int preambleBytes = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);

				if (compressedBytes is <= 0 or > MaximumBlockBytes
					|| plainBytes is <= 0 or > MaximumBlockBytes
					|| preambleBytes is < 0 or > 4096)
					continue;

				int compressedStart = start + BlockHeaderBytes + preambleBytes;
				if ((long)compressedStart + compressedBytes > data.Length)
					continue;

				var plain = TryInflate(data, compressedStart, compressedBytes, plainBytes);
				if (plain is null || Crc32(plain) != checksum)
					continue;

				if (plain.AsSpan().IndexOf(Float3ArrayMarker) >= 0)
					ExtractDisplayLists(plain, triangles);
			}

			if (triangles.Count < 3)
				return Mesh3D.Empty;

			return new Mesh3D(triangles.ToArray(), MeshUp.Y) { Units = MeshUnits.StatedMillimeters };
		}
		catch (Exception)
		{
			return Mesh3D.Empty;
		}
	}

	private static void ExtractDisplayLists(ReadOnlySpan<byte> buf, List<Vector3> outTriangles)
	{
		int pos = 0;
		while (pos < buf.Length)
		{
			int rel = buf[pos..].IndexOf(Float3ArrayMarker);
			if (rel < 0)
				break;

			int idx = pos + rel;
			if (idx + 16 > buf.Length)
				break;

			uint nVerts = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(idx + 12, 4));
			int vStart = idx + 16;
			long nrmHdrLong = (long)vStart + (long)nVerts * 12;
			if (nVerts < 3 || nVerts > 500_000 || nrmHdrLong + 16 + (long)nVerts * 12 > buf.Length)
			{
				pos = idx + 12;
				continue;
			}

			int nrmHdr = (int)nrmHdrLong;
			if (!buf.Slice(nrmHdr, 12).SequenceEqual(Float3ArrayMarker))
			{
				pos = idx + 12;
				continue;
			}

			uint nNorms = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(nrmHdr + 12, 4));
			if (nNorms != nVerts)
			{
				pos = idx + 12;
				continue;
			}

			// Read vertices and validate finiteness
			var verts = new Vector3[nVerts];
			bool valid = true;
			for (int k = 0; k < (int)nVerts; k++)
			{
				int off = vStart + k * 12;
				float x = BitConverter.ToSingle(buf.Slice(off, 4));
				float y = BitConverter.ToSingle(buf.Slice(off + 4, 4));
				float z = BitConverter.ToSingle(buf.Slice(off + 8, 4));
				if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
				{
					valid = false;
					break;
				}
				verts[k] = new Vector3(x * MetersToMillimeters, y * MetersToMillimeters, z * MetersToMillimeters);
			}

			if (!valid)
			{
				pos = idx + 12;
				continue;
			}

			// Locate strip_lengths right before the vertex array
			int[]? strips = null;
			int searchStart = Math.Max(0, idx - 4096);
			int shRel = buf[searchStart..idx].LastIndexOf(StripLengthMarker);
			if (shRel >= 0)
			{
				int shIdx = searchStart + shRel;
				if (shIdx + 16 <= idx)
				{
					uint nStrips = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(shIdx + 12, 4));
					if (nStrips > 0 && nStrips <= 10_000 && shIdx + 16 + (int)nStrips * 4 == idx)
					{
						var lens = new int[nStrips];
						long sum = 0;
						for (int s = 0; s < (int)nStrips; s++)
						{
							int l = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(shIdx + 16 + s * 4, 4));
							lens[s] = l;
							sum += l;
						}
						if (sum == nVerts)
							strips = lens;
					}
				}
			}

			strips ??= [(int)nVerts];

			int cur = 0;
			foreach (int len in strips)
			{
				for (int k = 0; k < len - 2; k++)
				{
					if ((k & 1) == 0)
					{
						outTriangles.Add(verts[cur + k]);
						outTriangles.Add(verts[cur + k + 1]);
						outTriangles.Add(verts[cur + k + 2]);
					}
					else
					{
						outTriangles.Add(verts[cur + k + 1]);
						outTriangles.Add(verts[cur + k]);
						outTriangles.Add(verts[cur + k + 2]);
					}
				}
				cur += len;
			}

			pos = nrmHdr + 16 + (int)nVerts * 12;
		}
	}

	private static byte[]? TryInflate(byte[] data, int offset, int compressedBytes, int plainBytes)
	{
		try
		{
			var plain = new byte[plainBytes];
			using var source = new MemoryStream(data, offset, compressedBytes, writable: false);
			using var inflate = new DeflateStream(source, CompressionMode.Decompress);
			inflate.ReadExactly(plain);
			return plain;
		}
		catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or OutOfMemoryException)
		{
			return null;
		}
	}

	private static uint Crc32(ReadOnlySpan<byte> data)
	{
		uint crc = 0xFFFFFFFFu;
		foreach (byte value in data)
		{
			crc ^= value;
			for (int bit = 0; bit < 8; bit++)
				crc = (crc >> 1) ^ (0xEDB88320u & (uint)(-(int)(crc & 1)));
		}
		return ~crc;
	}
}
