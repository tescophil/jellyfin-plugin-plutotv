using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Draws a 500x250 (2:1, like Pluto's own wide logos) transparent PNG logo for channels Pluto gives no logo for:
/// the channel name in white, on one to three lines, with a soft dark outline so it reads on any background.
/// The wide canvas matters: Jellyfin's TV guide right-aligns channel images in a wide box, so a square image
/// sat hard against the right edge while Pluto's logos filled the box and looked centred.
/// Dependency-free: glyph outlines come from an embedded font (Liberation Sans Bold, SIL OFL), rasterised here.
/// </summary>
public static class IconGenerator
{
    /// <summary>Bumped whenever the artwork changes, so browsers and Jellyfin fetch the new images.</summary>
    public const int Version = 3;

    private const int W = 500;
    private const int H = 250;
    private const int PadX = 75;
    private const int PadY = 50;
    private const double LineHeight = 1.18;
    private const double MaxFontPx = 58;
    private const int SubSamples = 4;

    private static readonly ConcurrentDictionary<string, byte[]> Cache = new();
    private static readonly Lazy<FontData?> Font = new(LoadFont);

    private sealed class Glyph
    {
        public int Advance;
        public List<(short X, short Y)[]> Contours = new();
    }

    private sealed class FontData
    {
        public int UnitsPerEm;
        public Dictionary<int, Glyph> Glyphs = new();
    }

    public static byte[] GetPng(string name)
    {
        if (Cache.Count > 2000)
        {
            Cache.Clear();
        }

        return Cache.GetOrAdd(name, Render);
    }

    private static FontData? LoadFont()
    {
        try
        {
            var asm = typeof(IconGenerator).Assembly;
            var resource = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("font.bin", StringComparison.Ordinal));
            if (resource == null)
            {
                return null;
            }

            using var stream = asm.GetManifestResourceStream(resource)!;
            using var r = new BinaryReader(stream);
            var count = r.ReadUInt16();
            var font = new FontData { UnitsPerEm = r.ReadUInt16() };
            for (var i = 0; i < count; i++)
            {
                var cp = r.ReadUInt16();
                var glyph = new Glyph { Advance = r.ReadInt16() };
                var contours = r.ReadUInt16();
                for (var c = 0; c < contours; c++)
                {
                    var n = r.ReadUInt16();
                    var pts = new (short, short)[n];
                    for (var p = 0; p < n; p++)
                    {
                        pts[p] = (r.ReadInt16(), r.ReadInt16());
                    }

                    glyph.Contours.Add(pts);
                }

                font.Glyphs[cp] = glyph;
            }

            return font;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or EndOfStreamException)
        {
            return null;
        }
    }

    private static Glyph GlyphFor(FontData font, char c) =>
        font.Glyphs.TryGetValue(c, out var g) ? g : font.Glyphs.TryGetValue('?', out var q) ? q : font.Glyphs[' '];

    private static double Width(FontData font, string text)
    {
        double w = 0;
        foreach (var c in text)
        {
            w += GlyphFor(font, c).Advance;
        }

        return w / font.UnitsPerEm;
    }

    /// <summary>All ways to split the words over 1, 2 or 3 lines.</summary>
    private static IEnumerable<string[]> Splits(string[] words)
    {
        yield return new[] { string.Join(' ', words) };
        for (var i = 1; i < words.Length; i++)
        {
            yield return new[] { string.Join(' ', words.Take(i)), string.Join(' ', words.Skip(i)) };
        }

        for (var i = 1; i < words.Length - 1; i++)
        {
            for (var j = i + 1; j < words.Length; j++)
            {
                yield return new[]
                {
                    string.Join(' ', words.Take(i)),
                    string.Join(' ', words.Skip(i).Take(j - i)),
                    string.Join(' ', words.Skip(j))
                };
            }
        }
    }

    private static byte[] Render(string name)
    {
        var font = Font.Value;
        var clean = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length == 0)
        {
            clean = "TV";
        }

        var alpha = new double[W * H];
        if (font != null)
        {
            DrawText(font, clean, alpha);
        }

        return EncodePng(Compose(alpha));
    }

    private static void DrawText(FontData font, string text, double[] coverage)
    {
        var words = text.Split(' ');
        const double AvailW = W - (2 * PadX);
        const double AvailH = H - (2 * PadY);
        string[]? bestLines = null;
        double bestScore = -1;
        double bestPx = 0;
        foreach (var lines in Splits(words))
        {
            var widest = lines.Max(l => Width(font, l));
            var px = Math.Min(Math.Min(AvailW / widest, AvailH / (lines.Length * LineHeight)), MaxFontPx);
            // Small tie-break towards the more even split ("Pluto TV / Motor+" over "Pluto / TV Motor+")
            // when both hit the size cap.
            var score = (px * (lines.Length == 1 ? 1.0 : lines.Length == 2 ? 0.95 : 0.8)) - (widest * 0.001);
            if (score > bestScore)
            {
                bestScore = score;
                bestPx = px;
                bestLines = lines;
            }
        }

        var lineList = bestLines!;
        var edges = new List<(double X0, double Y0, double X1, double Y1)>();
        var totalHeight = lineList.Length * LineHeight * bestPx;
        for (var li = 0; li < lineList.Length; li++)
        {
            var line = lineList[li];
            var x = (W - (Width(font, line) * bestPx)) / 2;
            var baseline = ((H - totalHeight) / 2) + (li * LineHeight * bestPx) + (LineHeight * bestPx / 2) + (0.35 * bestPx);
            foreach (var c in line)
            {
                var g = GlyphFor(font, c);
                foreach (var contour in g.Contours)
                {
                    for (var i = 0; i < contour.Length; i++)
                    {
                        var a = contour[i];
                        var b = contour[(i + 1) % contour.Length];
                        var y0 = baseline - (a.Y / (double)font.UnitsPerEm * bestPx);
                        var y1 = baseline - (b.Y / (double)font.UnitsPerEm * bestPx);
                        if (y0 != y1)
                        {
                            edges.Add((x + (a.X / (double)font.UnitsPerEm * bestPx), y0, x + (b.X / (double)font.UnitsPerEm * bestPx), y1));
                        }
                    }
                }

                x += g.Advance / (double)font.UnitsPerEm * bestPx;
            }
        }

        var crossings = new List<(double X, int Dir)>();
        for (var y = 0; y < H; y++)
        {
            for (var k = 0; k < SubSamples; k++)
            {
                var sy = y + ((k + 0.5) / SubSamples);
                crossings.Clear();
                foreach (var (x0, y0, x1, y1) in edges)
                {
                    if ((y0 <= sy && sy < y1) || (y1 <= sy && sy < y0))
                    {
                        var t = (sy - y0) / (y1 - y0);
                        crossings.Add((x0 + (t * (x1 - x0)), y1 > y0 ? 1 : -1));
                    }
                }

                crossings.Sort((p, q) => p.X.CompareTo(q.X));
                var winding = 0;
                for (var i = 0; i < crossings.Count - 1; i++)
                {
                    winding += crossings[i].Dir;
                    if (winding == 0)
                    {
                        continue;
                    }

                    var xa = Math.Max(crossings[i].X, 0);
                    var xb = Math.Min(crossings[i + 1].X, W);
                    if (xb <= xa)
                    {
                        continue;
                    }

                    var ia = (int)xa;
                    var ib = (int)xb;
                    var row = y * W;
                    if (ia == ib)
                    {
                        coverage[row + ia] += (xb - xa) / SubSamples;
                        continue;
                    }

                    coverage[row + ia] += (ia + 1 - xa) / SubSamples;
                    if (ib < W)
                    {
                        coverage[row + ib] += (xb - ib) / SubSamples;
                    }

                    for (var px = ia + 1; px < ib; px++)
                    {
                        coverage[row + px] += 1.0 / SubSamples;
                    }
                }
            }
        }

        for (var i = 0; i < coverage.Length; i++)
        {
            coverage[i] = Math.Min(1, coverage[i]);
        }
    }

    /// <summary>White text over a soft dark outline, as non-premultiplied RGBA.</summary>
    private static byte[] Compose(double[] cov)
    {
        const int Radius = 2;
        var tmp = new double[cov.Length];
        var dil = new double[cov.Length];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                double m = 0;
                for (var d = -Radius; d <= Radius; d++)
                {
                    var xx = x + d;
                    if (xx >= 0 && xx < W)
                    {
                        m = Math.Max(m, cov[(y * W) + xx]);
                    }
                }

                tmp[(y * W) + x] = m;
            }
        }

        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                double m = 0;
                for (var d = -Radius; d <= Radius; d++)
                {
                    var yy = y + d;
                    if (yy >= 0 && yy < H)
                    {
                        m = Math.Max(m, tmp[(yy * W) + x]);
                    }
                }

                dil[(y * W) + x] = m;
            }
        }

        var rgba = new byte[W * H * 4];
        for (var y = 0; y < H; y++)
        {
            for (var x = 0; x < W; x++)
            {
                var i = (y * W) + x;
                double soft = dil[i];
                var n = 1;
                if (x > 0) { soft += dil[i - 1]; n++; }
                if (x < W - 1) { soft += dil[i + 1]; n++; }
                if (y > 0) { soft += dil[i - W]; n++; }
                if (y < H - 1) { soft += dil[i + W]; n++; }
                var shadow = Math.Clamp(soft / n, 0, 1) * 0.65;
                var text = cov[i];
                var a = text + (shadow * (1 - text));
                var o = i * 4;
                if (a > 0)
                {
                    var c = text * 255 / a;
                    rgba[o] = rgba[o + 1] = rgba[o + 2] = (byte)Math.Clamp(Math.Round(c), 0, 255);
                    rgba[o + 3] = (byte)Math.Clamp(Math.Round(a * 255), 0, 255);
                }
            }
        }

        return rgba;
    }

    private static byte[] EncodePng(byte[] rgba)
    {
        var stride = (W * 4) + 1;
        var raw = new byte[H * stride];
        for (var y = 0; y < H; y++)
        {
            Buffer.BlockCopy(rgba, y * W * 4, raw, (y * stride) + 1, W * 4);
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true))
            {
                z.Write(raw, 0, raw.Length);
            }

            compressed = ms.ToArray();
        }

        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, W);
        WriteBe(ihdr, 4, H);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", compressed);
        WriteChunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void WriteBe(byte[] buf, int offset, uint value)
    {
        buf[offset] = (byte)(value >> 24);
        buf[offset + 1] = (byte)(value >> 16);
        buf[offset + 2] = (byte)(value >> 8);
        buf[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBe(len, 0, (uint)data.Length);
        s.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        var crcInput = new byte[4 + data.Length];
        Buffer.BlockCopy(typeBytes, 0, crcInput, 0, 4);
        Buffer.BlockCopy(data, 0, crcInput, 4, data.Length);
        var crc = new byte[4];
        WriteBe(crc, 0, Crc32(crcInput));
        s.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
