using AcFunDanmu;
using System.IO.Compression;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Covers the PNG decoding and module recovery that turn the QR response into terminal text.
/// </summary>
/// <remarks>
/// The tests build their own PNGs from the format specification, so the encoder and the decoder cannot share a
/// bug. The synthetic code carries the same three finder patterns a real one does, because the grid search keys
/// on those.
/// </remarks>
public sealed class QrCodeImageTests
{
    [Fact]
    public void DecodesAnEightBitGreyscalePng()
    {
        var pixels = new byte[] { 0, 255, 255, 0, 10, 200, 30, 40 };
        var png = EncodeGreyscale(4, 2, pixels);

        var image = QrCodeImage.DecodePng(png);

        Assert.Equal(2, image.GetLength(0));
        Assert.Equal(4, image.GetLength(1));
        Assert.True(image[0, 0]);
        Assert.False(image[0, 1]);
        Assert.False(image[0, 2]);
        Assert.True(image[0, 3]);
    }

    [Fact]
    public void RecoversTheModuleGridFromAScaledBitmap()
    {
        var expected = NewCode(21, scale: 4);
        var bitmap = Upscale(expected, scale: 4, quietZone: 4);

        var modules = QrCodeImage.ExtractModules(bitmap);

        Assert.Equal(expected.GetLength(0), modules.GetLength(0));
        for (var row = 0; row < expected.GetLength(0); row++)
        {
            for (var column = 0; column < expected.GetLength(1); column++)
            {
                Assert.Equal(expected[row, column], modules[row, column]);
            }
        }
    }

    [Fact]
    public void RendersTwoModuleRowsPerLine()
    {
        var modules = new bool[2, 2];
        modules[0, 0] = true;

        var text = QrCodeImage.ToConsoleText(modules, useAnsi: false, quietZone: 1);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length); // (2 modules + 2 quiet) / 2 rows per line
        Assert.Equal(4, lines[0].Length); // 2 modules + 2 quiet, one character per module
    }

    [Theory]
    [InlineData(true, true, '█')]
    [InlineData(true, false, '▀')]
    [InlineData(false, true, '▄')]
    [InlineData(false, false, ' ')]
    public void PacksTwoRowsIntoOneGlyph(bool top, bool bottom, char expected)
    {
        var modules = new bool[2, 1];
        modules[0, 0] = top;
        modules[1, 0] = bottom;

        var text = QrCodeImage.ToConsoleText(modules, useAnsi: false, quietZone: 0);

        Assert.Equal(expected, text[0]);
    }

    [Fact]
    public void RejectsANonPng()
    {
        Assert.Throws<InvalidDataException>(() => QrCodeImage.DecodePng([1, 2, 3]));
    }

    [Fact]
    public void RejectsAnImageWithNoDarkPixels()
    {
        var blank = new bool[8, 8];
        Assert.Throws<InvalidDataException>(() => QrCodeImage.ExtractModules(blank));
    }

    /// <summary>A grid with the three finder patterns a real QR always carries, and a stable pseudo-random body.</summary>
    private static bool[,] NewCode(int size, int scale)
    {
        var modules = new bool[size, size];
        var state = 12345u;

        for (var row = 0; row < size; row++)
        {
            for (var column = 0; column < size; column++)
            {
                state = state * 1664525 + 1013904223;
                modules[row, column] = (state >> 16) % 3 == 0;
            }
        }

        foreach (var (left, top) in new[] { (0, 0), (size - 7, 0), (0, size - 7) })
        {
            for (var row = 0; row < 7; row++)
            {
                for (var column = 0; column < 7; column++)
                {
                    modules[top + row, left + column] =
                        row is 0 or 6 || column is 0 or 6 || (row is >= 2 and <= 4 && column is >= 2 and <= 4);
                }
            }
        }

        return modules;
    }

    private static bool[,] Upscale(bool[,] modules, int scale, int quietZone)
    {
        var size = modules.GetLength(0);
        var pixels = size * scale + 2 * quietZone;
        var bitmap = new bool[pixels, pixels];

        for (var y = 0; y < size * scale; y++)
        {
            for (var x = 0; x < size * scale; x++)
                bitmap[y + quietZone, x + quietZone] = modules[y / scale, x / scale];
        }

        return bitmap;
    }

    /// <summary>Writes a non-interlaced 8-bit greyscale PNG. Dark pixels are 0, light pixels 255.</summary>
    private static byte[] EncodeGreyscale(int width, int height, byte[] pixels)
    {
        using var raw = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            raw.WriteByte(0); // filter: none
            raw.Write(pixels, y * width, width);
        }

        using var compressed = new MemoryStream();
        using (var deflate = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(deflate);
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var header = new byte[13];
        WriteBigEndian(header, 0, width);
        WriteBigEndian(header, 4, height);
        header[8] = 8;  // bit depth
        header[9] = 0;  // colour type: greyscale
        header[10] = 0; // deflate
        header[11] = 0; // adaptive filtering
        header[12] = 0; // no interlace

        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);

        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBigEndian(length, 0, data.Length);
        stream.Write(length);

        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);

        var crcInput = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, typeBytes.Length);

        var crc = new byte[4];
        WriteBigEndian(crc, 0, (int)Crc32(crcInput));
        stream.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }

        return ~crc;
    }

    private static void WriteBigEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }
}
