using System.IO.Compression;
using System.Text;

namespace AcFunDanmu;

/// <summary>
/// Turns the QR code PNG that AcFun returns into a module grid, and that grid into terminal text.
/// </summary>
/// <remarks>
/// The server hands back a raster image and nothing else, so the grid has to be recovered from pixels: decode
/// the PNG, find the dark bounding box, then pick the QR version whose module size divides that box evenly and
/// whose three finder patterns match. Only the PNG features these images use are implemented (non-interlaced,
/// bit depth 1 to 8, greyscale/RGB/palette/alpha), and anything else fails loudly instead of rendering garbage.
/// </remarks>
public static class QrCodeImage
{
    private const byte Threshold = 128;

    /// <summary>Decodes a PNG into a black-on-white bitmap. Indexed by <c>[y, x]</c>; true means a dark pixel.</summary>
    public static bool[,] DecodePng(byte[] png)
    {
        if (png is null) throw new ArgumentNullException(nameof(png));

        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (png.Length < 8 || !png.AsSpan(0, 8).SequenceEqual(signature))
            throw new InvalidDataException("Not a PNG image.");

        var width = 0;
        var height = 0;
        var bitDepth = 0;
        var colorType = 0;
        var interlace = 0;
        byte[]? palette = null;
        using var idat = new MemoryStream();

        var offset = 8;
        while (offset + 8 <= png.Length)
        {
            var length = ReadBigEndianInt32(png, offset);
            var type = Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png.AsSpan(offset + 8, length);

            switch (type)
            {
                case "IHDR":
                    width = ReadBigEndianInt32(png, offset + 8);
                    height = ReadBigEndianInt32(png, offset + 12);
                    bitDepth = data[8];
                    colorType = data[9];
                    interlace = data[12];
                    break;
                case "PLTE":
                    palette = data.ToArray();
                    break;
                case "IDAT":
                    idat.Write(data);
                    break;
                case "IEND":
                    offset = png.Length;
                    continue;
            }

            offset += 12 + length;
        }

        if (width <= 0 || height <= 0) throw new InvalidDataException("PNG has no usable IHDR chunk.");
        if (interlace != 0) throw new NotSupportedException("Interlaced PNGs are not supported.");
        if (bitDepth is not (1 or 2 or 4 or 8))
            throw new NotSupportedException($"Unsupported PNG bit depth {bitDepth}.");

        idat.Position = 0;
        using var raw = new MemoryStream();
#if NET6_0_OR_GREATER
        using (var inflate = new ZLibStream(idat, CompressionMode.Decompress)) inflate.CopyTo(raw);
#else
        Zlib.Inflate(idat, raw);
#endif
        var scanlines = raw.ToArray();

        var channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => throw new NotSupportedException($"Unsupported PNG colour type {colorType}."),
        };

        var bitsPerPixel = channels * bitDepth;
        var stride = (width * bitsPerPixel + 7) / 8;
        var filterUnit = Math.Max(1, bitsPerPixel / 8);

        var image = new bool[height, width];
        var previous = new byte[stride];
        var current = new byte[stride];
        var position = 0;

        for (var y = 0; y < height; y++)
        {
            if (position >= scanlines.Length) throw new InvalidDataException("PNG ended before the last scanline.");

            var filter = scanlines[position++];
            scanlines.AsSpan(position, stride).CopyTo(current);
            position += stride;

            Unfilter(filter, current, previous, filterUnit);

            for (var x = 0; x < width; x++)
                image[y, x] = SampleIsDark(current, x, bitDepth, colorType, palette);

            (previous, current) = (current, previous);
        }

        return image;
    }

    /// <summary>
    /// Recovers the QR module grid from a bitmap. Returns a square array indexed by <c>[row, column]</c>.
    /// </summary>
    public static bool[,] ExtractModules(bool[,] image)
    {
        if (image is null) throw new ArgumentNullException(nameof(image));

        var height = image.GetLength(0);
        var width = image.GetLength(1);

        var (minX, minY, maxX, maxY) = DarkBounds(image);
        var spanX = maxX - minX + 1;
        var spanY = maxY - minY + 1;

        var bestSize = 0;
        var bestScore = 0.0;

        // QR versions 1 to 40 are 21 to 177 modules, growing by 4.
        for (var size = 21; size <= 177; size += 4)
        {
            var moduleX = spanX / (double)size;
            var moduleY = spanY / (double)size;
            if (moduleX < 1 || moduleY < 1) continue;
            if (Math.Abs(moduleX - Math.Round(moduleX)) > 0.2 || Math.Abs(moduleY - Math.Round(moduleY)) > 0.2)
                continue;

            var score = FinderScore(image, minX, minY, size, moduleX, moduleY);
            if (score > bestScore)
            {
                bestScore = score;
                bestSize = size;
            }
        }

        if (bestSize == 0 || bestScore < 0.85)
            throw new InvalidDataException($"Could not locate the QR grid (best finder score {bestScore:P0}).");

        var moduleWide = spanX / (double)bestSize;
        var moduleHigh = spanY / (double)bestSize;
        var modules = new bool[bestSize, bestSize];

        for (var row = 0; row < bestSize; row++)
        {
            for (var column = 0; column < bestSize; column++)
            {
                var x = (int)(minX + (column + 0.5) * moduleWide);
                var y = (int)(minY + (row + 0.5) * moduleHigh);
                modules[row, column] = image[Math.Clamp(y, 0, height - 1), Math.Clamp(x, 0, width - 1)];
            }
        }

        return modules;
    }

    /// <summary>
    /// Renders a module grid as terminal text, two module rows per line.
    /// </summary>
    /// <remarks>
    /// Half-block glyphs pack two rows into one line, so a 45-module code is 49 columns by 25 lines instead of
    /// 98 by 49. A terminal cell is about twice as tall as it is wide, so one character per module and two
    /// modules per line keeps the code square.
    /// </remarks>
    /// <param name="modules">The grid from <see cref="ExtractModules"/>.</param>
    /// <param name="useAnsi">
    /// Paint a white background with black glyphs so the code reads on any theme. Skip this when writing to a
    /// log, where the escapes are noise.
    /// </param>
    public static string ToConsoleText(bool[,] modules, bool useAnsi = true, int quietZone = 2)
    {
        if (modules is null) throw new ArgumentNullException(nameof(modules));

        var size = modules.GetLength(0);
        var columns = size + 2 * quietZone;
        var rows = size + 2 * quietZone;

        var builder = new StringBuilder();

        for (var y = 0; y < rows; y += 2)
        {
            if (useAnsi) builder.Append("\u001b[47m\u001b[30m");

            for (var x = 0; x < columns; x++)
            {
                var top = IsDark(modules, x - quietZone, y - quietZone);
                var bottom = IsDark(modules, x - quietZone, y + 1 - quietZone);

                builder.Append((top, bottom) switch
                {
                    (true, true) => '█',
                    (true, false) => '▀',
                    (false, true) => '▄',
                    _ => ' ',
                });
            }

            if (useAnsi) builder.Append("\u001b[0m");
            builder.Append('\n');
        }

        return builder.ToString();
    }

    private static bool IsDark(bool[,] modules, int column, int row) =>
        row >= 0 && row < modules.GetLength(0) && column >= 0 && column < modules.GetLength(1) &&
        modules[row, column];
    private static (int MinX, int MinY, int MaxX, int MaxY) DarkBounds(bool[,] image)
    {
        var height = image.GetLength(0);
        var width = image.GetLength(1);

        var minX = width;
        var minY = height;
        var maxX = -1;
        var maxY = -1;

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (!image[y, x]) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        if (maxX < 0) throw new InvalidDataException("The image has no dark pixels, so it holds no QR code.");

        return (minX, minY, maxX, maxY);
    }

    /// <summary>
    /// Scores how well the three finder patterns match a 7-module square with a dark ring, light ring and dark
    /// 3x3 core. This is what identifies the module size when several divisors fit the bounding box.
    /// </summary>
    private static double FinderScore(bool[,] image, int originX, int originY, int size, double moduleX,
        double moduleY)
    {
        (int Column, int Row)[] corners = [(0, 0), (size - 7, 0), (0, size - 7)];

        var matches = 0;
        var total = 0;

        foreach (var (cornerColumn, cornerRow) in corners)
        {
            for (var row = 0; row < 7; row++)
            {
                for (var column = 0; column < 7; column++)
                {
                    var expected = row is 0 or 6 || column is 0 or 6 ||
                                   (row is >= 2 and <= 4 && column is >= 2 and <= 4);

                    var x = (int)(originX + (cornerColumn + column + 0.5) * moduleX);
                    var y = (int)(originY + (cornerRow + row + 0.5) * moduleY);

                    if (y < 0 || y >= image.GetLength(0) || x < 0 || x >= image.GetLength(1)) return 0;

                    if (image[y, x] == expected) matches++;
                    total++;
                }
            }
        }

        return total == 0 ? 0 : matches / (double)total;
    }

    private static void Unfilter(byte filter, byte[] current, byte[] previous, int unit)
    {
        switch (filter)
        {
            case 0:
                return;
            case 1:
                for (var i = unit; i < current.Length; i++) current[i] = (byte)(current[i] + current[i - unit]);
                return;
            case 2:
                for (var i = 0; i < current.Length; i++) current[i] = (byte)(current[i] + previous[i]);
                return;
            case 3:
                for (var i = 0; i < current.Length; i++)
                {
                    var left = i >= unit ? current[i - unit] : 0;
                    current[i] = (byte)(current[i] + ((left + previous[i]) >> 1));
                }
                return;
            case 4:
                for (var i = 0; i < current.Length; i++)
                {
                    var left = i >= unit ? current[i - unit] : 0;
                    var upLeft = i >= unit ? previous[i - unit] : 0;
                    current[i] = (byte)(current[i] + Paeth(left, previous[i], upLeft));
                }
                return;
            default:
                throw new InvalidDataException($"Unknown PNG filter type {filter}.");
        }
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        var distanceLeft = Math.Abs(estimate - left);
        var distanceUp = Math.Abs(estimate - up);
        var distanceUpLeft = Math.Abs(estimate - upLeft);

        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft) return left;
        return distanceUp <= distanceUpLeft ? up : upLeft;
    }

    private static bool SampleIsDark(byte[] scanline, int x, int bitDepth, int colorType, byte[]? palette)
    {
        switch (colorType)
        {
            case 0: // greyscale
            case 3: // palette index
            {
                var value = ReadSample(scanline, x, bitDepth);
                if (colorType == 3)
                {
                    if (palette == null) throw new InvalidDataException("Palette image without a PLTE chunk.");
                    var index = value * 3;
                    return (palette[index] * 299 + palette[index + 1] * 587 + palette[index + 2] * 114) / 1000 <
                           Threshold;
                }

                // Scale to 0-255 so the threshold means the same thing at every depth.
                return value * 255 / ((1 << bitDepth) - 1) < Threshold;
            }
            case 2: // RGB
            case 6: // RGBA
            {
                var pixel = x * (colorType == 6 ? 4 : 3);
                var luminance = (scanline[pixel] * 299 + scanline[pixel + 1] * 587 + scanline[pixel + 2] * 114) / 1000;
                return luminance < Threshold;
            }
            case 4: // greyscale + alpha
            {
                var pixel = x * 2;
                var alpha = scanline[pixel + 1];
                var value = (scanline[pixel] * alpha + 255 * (255 - alpha)) / 255;
                return value < Threshold;
            }
            default:
                throw new NotSupportedException($"Unsupported PNG colour type {colorType}.");
        }
    }

    private static int ReadSample(byte[] scanline, int x, int bitDepth)
    {
        if (bitDepth == 8) return scanline[x];

        var bitIndex = x * bitDepth;
        var shift = 8 - bitDepth - (bitIndex % 8);
        return (scanline[bitIndex / 8] >> shift) & ((1 << bitDepth) - 1);
    }

    private static int ReadBigEndianInt32(byte[] buffer, int offset) =>
        (buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3];
}
