#nullable disable // Also compiled by nullable-enabled offline tests; this legacy codec returns null on invalid input.
using System;
using System.IO;
using System.IO.Compression;

namespace AIPortraits;

public static class PngEncoder
{
	private static readonly uint[] CrcTable = BuildCrcTable();
	private static readonly byte[] CompactColor = BuildCompactColorTable();

	public static byte[] EncodeRgba(byte[] rgba, int width, int height)
		=> EncodeRgba(rgba, width, height, compact: false);

	// Keep the exact canvas and alpha. Rounding each color to 64 levels changes it by at most two steps.
	public static byte[] EncodeCompactRgba(byte[] rgba, int width, int height)
		=> EncodeRgba(rgba, width, height, compact: true);

	private static byte[] EncodeRgba(byte[] rgba, int width, int height, bool compact)
	{
		if (rgba == null || width <= 0 || height <= 0)
		{
			return null;
		}
		if ((long)width * height > rgba.Length / 4 || (width * 4L + 1) * height > int.MaxValue)
		{
			return null;
		}
		using MemoryStream memoryStream = new MemoryStream();
		memoryStream.Write(new byte[8] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
		using (MemoryStream memoryStream2 = new MemoryStream())
		{
			WriteBE(memoryStream2, width);
			WriteBE(memoryStream2, height);
			memoryStream2.WriteByte(8);
			memoryStream2.WriteByte(6);
			memoryStream2.WriteByte(0);
			memoryStream2.WriteByte(0);
			memoryStream2.WriteByte(0);
			WriteChunk(memoryStream, "IHDR", memoryStream2.ToArray());
		}
		int num = width * 4;
		byte[] array = new byte[(num + 1) * height];
		if (compact)
		{
			FilterCompactScanlines(rgba, array, num, height);
		}
		else
		{
			for (int i = 0; i < height; i++)
				Buffer.BlockCopy(rgba, i * num, array, i * (num + 1) + 1, num);
		}
		byte[] data = ZlibCompress(array);
		WriteChunk(memoryStream, "IDAT", data);
		WriteChunk(memoryStream, "IEND", new byte[0]);
		return memoryStream.ToArray();
	}

	private static byte[] BuildCompactColorTable()
	{
		var table = new byte[256];
		for (int value = 0; value < table.Length; value++)
		{
			int level = (value * 63 + 127) / 255;
			table[value] = (byte)((level * 255 + 31) / 63);
		}
		return table;
	}

	private static void FilterCompactScanlines(byte[] pixels, byte[] output, int stride, int height)
	{
		var previous = new byte[stride];
		var current = new byte[stride];
		var candidate = new byte[stride];
		for (int y = 0; y < height; y++)
		{
			int row = y * stride;
			for (int i = 0; i < stride; i += 4)
			{
				current[i] = CompactColor[pixels[row + i]];
				current[i + 1] = CompactColor[pixels[row + i + 1]];
				current[i + 2] = CompactColor[pixels[row + i + 2]];
				current[i + 3] = pixels[row + i + 3];
			}
			int offset = y * (stride + 1);
			long bestScore = long.MaxValue;
			for (int filter = 0; filter <= 4; filter++)
			{
				long score = 0;
				for (int i = 0; i < stride; i++)
				{
					int left = i >= 4 ? current[i - 4] : 0;
					int above = previous[i];
					int predictor = filter switch
					{
						1 => left,
						2 => above,
						3 => (left + above) / 2,
						4 => Paeth(left, above, i >= 4 ? previous[i - 4] : 0),
						_ => 0
					};
					byte residual = unchecked((byte)(current[i] - predictor));
					candidate[i] = residual;
					score += Math.Min(residual, 256 - residual);
				}
				if (score >= bestScore) continue;
				bestScore = score;
				output[offset] = (byte)filter;
				Buffer.BlockCopy(candidate, 0, output, offset + 1, stride);
			}
			byte[] swap = previous;
			previous = current;
			current = swap;
		}
	}

	private static int Paeth(int left, int above, int diagonal)
	{
		int estimate = left + above - diagonal;
		int leftDistance = Math.Abs(estimate - left);
		int aboveDistance = Math.Abs(estimate - above);
		int diagonalDistance = Math.Abs(estimate - diagonal);
		return leftDistance <= aboveDistance && leftDistance <= diagonalDistance ? left
			: aboveDistance <= diagonalDistance ? above : diagonal;
	}

	public static byte[] EncodeRgb(byte[] rgb, int width, int height)
	{
		if (rgb == null || width <= 0 || height <= 0)
		{
			return null;
		}
		if (rgb.Length < width * height * 3)
		{
			return null;
		}
		using MemoryStream memoryStream = new MemoryStream();
		memoryStream.Write(new byte[8] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
		using (MemoryStream memoryStream2 = new MemoryStream())
		{
			WriteBE(memoryStream2, width);
			WriteBE(memoryStream2, height);
			memoryStream2.WriteByte(8);
			memoryStream2.WriteByte(2);
			memoryStream2.WriteByte(0);
			memoryStream2.WriteByte(0);
			memoryStream2.WriteByte(0);
			WriteChunk(memoryStream, "IHDR", memoryStream2.ToArray());
		}
		int rowBytes = width * 3;
		byte[] scanlines = new byte[(rowBytes + 1) * height];
		for (int y = 0; y < height; y++)
		{
			scanlines[y * (rowBytes + 1)] = 0;
			Buffer.BlockCopy(rgb, y * rowBytes, scanlines, y * (rowBytes + 1) + 1, rowBytes);
		}
		WriteChunk(memoryStream, "IDAT", ZlibCompress(scanlines));
		WriteChunk(memoryStream, "IEND", new byte[0]);
		return memoryStream.ToArray();
	}

	private static byte[] ZlibCompress(byte[] data)
	{
		using MemoryStream memoryStream = new MemoryStream();
		memoryStream.WriteByte(120);
		memoryStream.WriteByte(1);
		using (DeflateStream deflateStream = new DeflateStream(memoryStream, CompressionLevel.Optimal, leaveOpen: true))
		{
			deflateStream.Write(data, 0, data.Length);
		}
		uint num = Adler32(data);
		memoryStream.WriteByte((byte)((num >> 24) & 0xFF));
		memoryStream.WriteByte((byte)((num >> 16) & 0xFF));
		memoryStream.WriteByte((byte)((num >> 8) & 0xFF));
		memoryStream.WriteByte((byte)(num & 0xFF));
		return memoryStream.ToArray();
	}

	private static uint Adler32(byte[] data)
	{
		uint num = 1u;
		uint num2 = 0u;
		foreach (byte b in data)
		{
			num = (num + b) % 65521;
			num2 = (num2 + num) % 65521;
		}
		return (num2 << 16) | num;
	}

	private static void WriteChunk(Stream s, string type, byte[] data)
	{
		WriteBE(s, data.Length);
		byte[] array = new byte[4];
		for (int i = 0; i < 4; i++)
		{
			array[i] = (byte)type[i];
		}
		s.Write(array, 0, 4);
		s.Write(data, 0, data.Length);
		byte[] array2 = new byte[4 + data.Length];
		Buffer.BlockCopy(array, 0, array2, 0, 4);
		Buffer.BlockCopy(data, 0, array2, 4, data.Length);
		WriteBE(s, (int)Crc32(array2));
	}

	private static void WriteBE(Stream s, int value)
	{
		s.WriteByte((byte)((value >> 24) & 0xFF));
		s.WriteByte((byte)((value >> 16) & 0xFF));
		s.WriteByte((byte)((value >> 8) & 0xFF));
		s.WriteByte((byte)(value & 0xFF));
	}

	private static uint[] BuildCrcTable()
	{
		var table = new uint[256];
		for (uint value = 0; value < table.Length; value++)
		{
			uint crc = value;
			for (int bit = 0; bit < 8; bit++)
			{
				crc = ((crc & 1) != 0 ? 0xEDB88320u : 0u) ^ (crc >> 1);
			}
			table[value] = crc;
		}
		return table;
	}

	private static uint Crc32(byte[] data)
	{
		uint num3 = uint.MaxValue;
		foreach (byte b in data)
		{
			num3 = CrcTable[(num3 ^ b) & 0xFF] ^ (num3 >> 8);
		}
		return num3 ^ 0xFFFFFFFFu;
	}
}
