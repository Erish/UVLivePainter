using System.IO.Compression;

namespace UVLivePainter.Core;

/// <summary>
/// Minimal PNG codec (8-bit RGBA encode; decode gray / RGB / palette /
/// gray+alpha / RGBA at 8 or 16 bits, non-interlaced). The app uses
/// WIC for image files, but the core codec keeps PNG round-trips
/// testable off Windows and provides a fallback save path.
/// Pixel order in/out is TextureBitmap's BGRA, rows top-down.
/// </summary>
public static class PngCodec
{
    private static readonly byte[] Signature =
        { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static byte[] Encode(TextureBitmap bitmap)
    {
        using var output = new MemoryStream();
        output.Write(Signature);
        var ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, (uint)bitmap.Width);
        WriteBigEndian(ihdr, 4, (uint)bitmap.Height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // color type RGBA
        WriteChunk(output, "IHDR", ihdr);

        // Raw scanlines: filter byte 0 + RGBA (convert from BGRA).
        var raw = new byte[(bitmap.Width * 4 + 1) * bitmap.Height];
        for (var y = 0; y < bitmap.Height; y++)
        {
            var rowStart = y * (bitmap.Width * 4 + 1);
            raw[rowStart] = 0;
            for (var x = 0; x < bitmap.Width; x++)
            {
                var si = (y * bitmap.Width + x) * 4;
                var di = rowStart + 1 + x * 4;
                raw[di] = bitmap.Pixels[si + 2];
                raw[di + 1] = bitmap.Pixels[si + 1];
                raw[di + 2] = bitmap.Pixels[si];
                raw[di + 3] = bitmap.Pixels[si + 3];
            }
        }
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, true))
            zlib.Write(raw);
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    public static TextureBitmap Decode(byte[] data)
    {
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(Signature))
            throw new InvalidDataException("PNGファイルではありません。");
        var offset = 8;
        var width = 0;
        var height = 0;
        var bitDepth = 8;
        var colorType = 6;
        var interlace = 0;
        byte[]? palette = null;
        byte[]? transparency = null;
        using var idat = new MemoryStream();
        while (offset + 12 <= data.Length)
        {
            var length = (int)ReadBigEndian(data, offset);
            var type = System.Text.Encoding.ASCII.GetString(data, offset + 4, 4);
            var chunk = data.AsSpan(offset + 8, length);
            switch (type)
            {
                case "IHDR":
                    width = (int)ReadBigEndian(data, offset + 8);
                    height = (int)ReadBigEndian(data, offset + 12);
                    bitDepth = chunk[8];
                    colorType = chunk[9];
                    interlace = chunk[12];
                    break;
                case "PLTE": palette = chunk.ToArray(); break;
                case "tRNS": transparency = chunk.ToArray(); break;
                case "IDAT": idat.Write(chunk); break;
                case "IEND": offset = data.Length; break;
            }
            offset += 12 + length;
        }
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("PNGヘッダーが不正です。");
        if (interlace != 0)
            throw new NotSupportedException("インターレースPNGは未対応です。");
        if (bitDepth is not (8 or 16))
            throw new NotSupportedException($"ビット深度 {bitDepth} のPNGは未対応です。");

        var channels = colorType switch
        {
            0 => 1, // gray
            2 => 3, // RGB
            3 => 1, // palette
            4 => 2, // gray + alpha
            6 => 4, // RGBA
            _ => throw new NotSupportedException($"カラータイプ {colorType} のPNGは未対応です。"),
        };
        var bytesPerSample = bitDepth / 8;
        var rowBytes = width * channels * bytesPerSample;
        var bpp = channels * bytesPerSample;

        idat.Position = 0;
        using var inflated = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
            zlib.CopyTo(inflated);
        var raw = inflated.ToArray();
        if (raw.Length < (rowBytes + 1) * height)
            throw new InvalidDataException("PNGデータが不足しています。");

        // Undo per-row filters.
        var rows = new byte[rowBytes * height];
        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (rowBytes + 1)];
            var src = y * (rowBytes + 1) + 1;
            var dst = y * rowBytes;
            for (var x = 0; x < rowBytes; x++)
            {
                var left = x >= bpp ? rows[dst + x - bpp] : 0;
                var up = y > 0 ? rows[dst - rowBytes + x] : 0;
                var upLeft = y > 0 && x >= bpp ? rows[dst - rowBytes + x - bpp] : 0;
                var value = raw[src + x];
                rows[dst + x] = filter switch
                {
                    0 => value,
                    1 => (byte)(value + left),
                    2 => (byte)(value + up),
                    3 => (byte)(value + (left + up) / 2),
                    4 => (byte)(value + Paeth(left, up, upLeft)),
                    _ => throw new InvalidDataException($"未知のPNGフィルターです: {filter}"),
                };
            }
        }

        var bitmap = new TextureBitmap(width, height, Rgba.Transparent);
        byte Sample(int pixel, int channel)
        {
            var index = (pixel * channels + channel) * bytesPerSample;
            return rows[index]; // 16-bit: keep the high byte
        }
        for (var i = 0; i < width * height; i++)
        {
            byte r, g, b, a = 255;
            switch (colorType)
            {
                case 0:
                    r = g = b = Sample(i, 0);
                    break;
                case 2:
                    r = Sample(i, 0); g = Sample(i, 1); b = Sample(i, 2);
                    break;
                case 3:
                {
                    var index = Sample(i, 0);
                    if (palette == null || index * 3 + 2 >= palette.Length)
                        throw new InvalidDataException("PNGパレットが不正です。");
                    r = palette[index * 3];
                    g = palette[index * 3 + 1];
                    b = palette[index * 3 + 2];
                    if (transparency != null && index < transparency.Length)
                        a = transparency[index];
                    break;
                }
                case 4:
                    r = g = b = Sample(i, 0);
                    a = Sample(i, 1);
                    break;
                default:
                    r = Sample(i, 0); g = Sample(i, 1);
                    b = Sample(i, 2); a = Sample(i, 3);
                    break;
            }
            bitmap.Pixels[i * 4] = b;
            bitmap.Pixels[i * 4 + 1] = g;
            bitmap.Pixels[i * 4 + 2] = r;
            bitmap.Pixels[i * 4 + 3] = a;
        }
        bitmap.MarkAllDirty();
        return bitmap;
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var header = new byte[8];
        WriteBigEndian(header, 0, (uint)data.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(header, 4);
        output.Write(header);
        output.Write(data);
        var crcData = new byte[4 + data.Length];
        Array.Copy(header, 4, crcData, 0, 4);
        data.CopyTo(crcData, 4);
        var crc = new byte[4];
        WriteBigEndian(crc, 0, Crc32(crcData));
        output.Write(crc);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint ReadBigEndian(byte[] buffer, int offset) =>
        (uint)((buffer[offset] << 24) | (buffer[offset + 1] << 16) |
               (buffer[offset + 2] << 8) | buffer[offset + 3]);

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
