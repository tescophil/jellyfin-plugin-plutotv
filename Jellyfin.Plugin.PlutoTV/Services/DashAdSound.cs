using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// The sound of Pluto's on-the-fly ("clik") ads, taken from the DASH version of the channel.
/// In HLS these ads come with picture only, on every quality level. The DASH version of the same session lists the
/// same ads (a Period whose id starts with the ad's id) with a separate, unprotected AAC track. This class finds an ad
/// there, downloads its sound once, and cuts it into MPEG-TS pieces that line up with the HLS segments.
/// </summary>
public sealed partial class DashAdSound
{
    private const int AudioPid = 0x101;
    private const int PmtPid = 0x1000;

    private readonly HttpClient _http;
    // Shared by all streams: Pluto reuses a small set of ads across channels and sessions, so an ad's sound found
    // once is kept (about 400 KB each) for the next time any stream plays it.
    private const int MaxCached = 40;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AdTrack> _ads = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Frames Frames, long Used)> _frames = new(StringComparer.OrdinalIgnoreCase);
    private string? _mpdUrl;
    private long _lastFetch;

    public DashAdSound(HttpClient http, string hlsMasterUrl)
    {
        _http = http;
        _mpdUrl = DashUrl(hlsMasterUrl);
    }

    /// <summary>The manifest address being read, without its query, for the log.</summary>
    public string Where => _mpdUrl == null ? "-" : _mpdUrl.Split('?')[0];

    /// <summary>The DASH manifest of the stream whose HLS master is <paramref name="hlsMasterUrl"/>, same session.</summary>
    public static string? DashUrl(string hlsMasterUrl)
    {
        if (!hlsMasterUrl.Contains("/stitch/hls/", StringComparison.Ordinal))
        {
            return null;
        }

        var q = hlsMasterUrl.IndexOf('?', StringComparison.Ordinal);
        var path = q < 0 ? hlsMasterUrl : hlsMasterUrl[..q];
        var query = q < 0 ? string.Empty : hlsMasterUrl[q..];
        path = path.Replace("/stitch/hls/", "/stitch/dash/", StringComparison.Ordinal);
        var slash = path.LastIndexOf('/');
        return path[..(slash + 1)] + "main.mpd" + query;
    }

    /// <summary>The ad id in a clik segment's address (<c>id3(p=clik,id=...)</c>), or null.</summary>
    public static string? ClikId(Uri uri)
    {
        var m = ClikRx().Match(Uri.UnescapeDataString(uri.OriginalString));
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>The segment's number within its ad (the <c>/N.ts</c> at the end of a clik address), or null.</summary>
    public static int? IndexInAd(Uri uri)
    {
        var m = IndexRx().Match(uri.AbsolutePath);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>
    /// MPEG-TS with the ad's sound from <paramref name="from"/> to <paramref name="to"/> seconds into the ad, its first
    /// timestamp at <paramref name="ptsAtFrom"/> (90 kHz). Null when the ad is not in the DASH manifest or has no sound.
    /// </summary>
    public async Task<byte[]?> GetAsync(string adId, double from, double to, long ptsAtFrom, CancellationToken ct)
    {
        var frames = await GetFramesAsync(adId, ct).ConfigureAwait(false);
        if (frames == null)
        {
            return null;
        }

        return frames.ToTs(from, to, ptsAtFrom);
    }

    /// <summary>Seconds of sound the ad has in DASH, once it has been fetched; 0 otherwise.</summary>
    public double Length(string adId) => _frames.TryGetValue(adId, out var f) ? f.Frames.Length : 0;

    private async Task<Frames?> GetFramesAsync(string adId, CancellationToken ct)
    {
        if (_frames.TryGetValue(adId, out var have))
        {
            _frames[adId] = (have.Frames, Environment.TickCount64);
            return have.Frames;
        }

        if (!_ads.ContainsKey(adId))
        {
            await RefreshAsync(ct).ConfigureAwait(false);
        }

        if (!_ads.TryGetValue(adId, out var ad))
        {
            return null;
        }

        var init = await GetBytesAsync(ad.Init, ct).ConfigureAwait(false);
        var config = AudioConfig.FromInit(init) ?? throw new IOException("DASH ad sound: no AAC setup in init segment");
        var frames = new Frames(config);
        var parts = await Task.WhenAll(ad.Segments.Select(seg => GetBytesAsync(seg.Url, ct))).ConfigureAwait(false);
        for (var i = 0; i < parts.Length; i++)
        {
            frames.AddFragment(parts[i], ad.Segments[i].T, ad.Timescale);
        }

        if (_frames.Count >= MaxCached)
        {
            foreach (var old in _frames.OrderBy(f => f.Value.Used).Take(_frames.Count - MaxCached + 1).ToList())
            {
                _frames.TryRemove(old.Key, out _);
            }
        }

        _frames[adId] = (frames, Environment.TickCount64);
        return frames;
    }

    /// <summary>Reads the DASH manifest and notes every ad in it with its sound track.</summary>
    private async Task RefreshAsync(CancellationToken ct)
    {
        if (_mpdUrl == null || Environment.TickCount64 - _lastFetch < 3000)
        {
            return;
        }

        _lastFetch = Environment.TickCount64;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        using var req = new HttpRequestMessage(HttpMethod.Get, _mpdUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", PlutoClient.UserAgent);
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        var final = resp.RequestMessage?.RequestUri ?? new Uri(_mpdUrl);
        var ads = ParseAds(text, final, out var location);
        if (_ads.Count > 500)
        {
            _ads.Clear();
        }

        foreach (var ad in ads)
        {
            _ads[ad.Id] = ad;
        }

        // Keep to the same DASH session from now on, as players do.
        if (location != null)
        {
            _mpdUrl = location;
        }
    }

    /// <summary>The ads (Periods named after a Pluto ad id) and their sound tracks in a DASH manifest.</summary>
    public static List<AdTrack> ParseAds(string mpd, Uri baseUri, out string? location)
    {
        var doc = XDocument.Parse(mpd);
        XNamespace d = "urn:mpeg:dash:schema:mpd:2011";
        var root = doc.Root!;
        var loc = root.Element(d + "Location")?.Value.Trim();
        location = string.IsNullOrEmpty(loc) ? null : new Uri(baseUri, loc).ToString();
        var mpdBase = Join(baseUri, root.Element(d + "BaseURL")?.Value);
        var result = new List<AdTrack>();
        foreach (var period in root.Elements(d + "Period"))
        {
            var id = (string?)period.Attribute("id") ?? string.Empty;
            var m = PeriodIdRx().Match(id);
            if (!m.Success)
            {
                continue;
            }

            var audio = period.Elements(d + "AdaptationSet").FirstOrDefault(a =>
                (string?)a.Attribute("contentType") == "audio"
                || ((string?)a.Attribute("mimeType"))?.StartsWith("audio", StringComparison.Ordinal) == true);
            if (audio == null || audio.Element(d + "ContentProtection") != null)
            {
                continue;
            }

            var rep = audio.Element(d + "Representation");
            var tmpl = rep?.Element(d + "SegmentTemplate") ?? audio.Element(d + "SegmentTemplate");
            if (rep == null || tmpl == null)
            {
                continue;
            }

            var b = Join(Join(Join(mpdBase, period.Element(d + "BaseURL")?.Value), audio.Element(d + "BaseURL")?.Value), rep.Element(d + "BaseURL")?.Value);
            var timescale = long.Parse((string?)tmpl.Attribute("timescale") ?? "1", CultureInfo.InvariantCulture);
            var number = long.Parse((string?)tmpl.Attribute("startNumber") ?? "1", CultureInfo.InvariantCulture);
            var media = (string?)tmpl.Attribute("media") ?? string.Empty;
            var init = (string?)tmpl.Attribute("initialization") ?? string.Empty;
            var repId = (string?)rep.Attribute("id") ?? string.Empty;
            var segments = new List<(Uri Url, long T)>();
            long t = 0;
            foreach (var s in tmpl.Element(d + "SegmentTimeline")?.Elements(d + "S") ?? Enumerable.Empty<XElement>())
            {
                if (s.Attribute("t") is { } ta)
                {
                    t = long.Parse(ta.Value, CultureInfo.InvariantCulture);
                }

                var dur = long.Parse((string?)s.Attribute("d") ?? "0", CultureInfo.InvariantCulture);
                var repeat = int.Parse((string?)s.Attribute("r") ?? "0", CultureInfo.InvariantCulture);
                for (var i = 0; i <= repeat; i++)
                {
                    segments.Add((new Uri(b, Fill(media, repId, number, t)), t));
                    number++;
                    t += dur;
                }
            }

            if (segments.Count == 0)
            {
                continue;
            }

            result.Add(new AdTrack(m.Groups[1].Value, new Uri(b, Fill(init, repId, number, 0)), segments, timescale));
        }

        return result;
    }

    private static Uri Join(Uri baseUri, string? relative) =>
        string.IsNullOrWhiteSpace(relative) ? baseUri : new Uri(baseUri, relative.Trim());

    private static string Fill(string template, string repId, long number, long time) =>
        NumberRx().Replace(
            template.Replace("$RepresentationID$", repId, StringComparison.Ordinal)
                .Replace("$Time$", time.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
            m => number.ToString(m.Groups[1].Success ? "D" + m.Groups[1].Value : "D", CultureInfo.InvariantCulture));

    private async Task<byte[]> GetBytesAsync(Uri url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", PlutoClient.UserAgent);
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
    }

    [GeneratedRegex(@"id3\(p=clik,id=([0-9a-fA-F]+)\)")]
    private static partial Regex ClikRx();

    [GeneratedRegex(@"/(\d+)\.ts$")]
    private static partial Regex IndexRx();

    [GeneratedRegex(@"^([0-9a-fA-F]{24})-\d+$")]
    private static partial Regex PeriodIdRx();

    [GeneratedRegex(@"\$Number(?:%0(\d+)d)?\$")]
    private static partial Regex NumberRx();

    /// <summary>One ad's sound track in the DASH manifest.</summary>
    public sealed record AdTrack(string Id, Uri Init, List<(Uri Url, long T)> Segments, long Timescale);

    /// <summary>AAC setup from the init segment's <c>esds</c> box.</summary>
    public sealed record AudioConfig(int ObjectType, int FrequencyIndex, int Channels, int SampleRate)
    {
        private static readonly int[] Rates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };

        public static AudioConfig? FromInit(ReadOnlySpan<byte> init)
        {
            // Find the DecoderSpecificInfo (tag 5) inside esds: the AudioSpecificConfig.
            var esds = init.IndexOf("esds"u8);
            if (esds < 0)
            {
                return null;
            }

            for (var i = esds + 8; i + 3 < init.Length && i < esds + 200; i++)
            {
                if (init[i] != 0x05)
                {
                    continue;
                }

                // Descriptor length: up to 4 bytes of 7 bits each.
                var j = i + 1;
                var len = 0;
                for (var k = 0; k < 4 && j < init.Length; k++, j++)
                {
                    len = (len << 7) | (init[j] & 0x7F);
                    if ((init[j] & 0x80) == 0)
                    {
                        j++;
                        break;
                    }
                }

                if (len < 2 || j + 2 > init.Length)
                {
                    continue;
                }

                var objectType = init[j] >> 3;
                var freq = ((init[j] & 0x07) << 1) | (init[j + 1] >> 7);
                var channels = (init[j + 1] >> 3) & 0x0F;
                if (objectType is < 1 or > 4 || freq >= Rates.Length || channels is < 1 or > 7)
                {
                    continue;
                }

                return new AudioConfig(objectType, freq, channels, Rates[freq]);
            }

            return null;
        }
    }

    /// <summary>The ad's AAC frames with their times, and the cutting of them into MPEG-TS.</summary>
    public sealed class Frames
    {
        private readonly AudioConfig _config;
        private readonly List<(double Time, byte[] Data)> _frames = new();
        private byte _cc;

        public Frames(AudioConfig config) => _config = config;

        public int Count => _frames.Count;

        public double Length => _frames.Count == 0 ? 0 : _frames[^1].Time + (1024.0 / _config.SampleRate);

        /// <summary>Adds the samples of one fMP4 fragment (moof + mdat).</summary>
        public void AddFragment(ReadOnlySpan<byte> data, long fallbackTime, long timescale)
        {
            var pos = 0;
            while (pos + 8 <= data.Length)
            {
                var size = (int)BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);
                var type = data.Slice(pos + 4, 4);
                if (size < 8 || pos + size > data.Length)
                {
                    break;
                }

                if (type.SequenceEqual("moof"u8))
                {
                    ReadMoof(data, pos, size, fallbackTime, timescale);
                }

                pos += size;
            }
        }

        private void ReadMoof(ReadOnlySpan<byte> data, int moofStart, int moofSize, long fallbackTime, long timescale)
        {
            var moof = data.Slice(moofStart, moofSize);
            long baseTime = fallbackTime;
            uint defaultDuration = 1024, defaultSize = 0;
            long? baseOffset = null;
            foreach (var (type, start, size) in Boxes(moof, 8))
            {
                if (type != "traf")
                {
                    continue;
                }

                var traf = moof.Slice(start, size);
                foreach (var (t, s, n) in Boxes(traf, 8))
                {
                    var box = traf.Slice(s, n);
                    var flags = BinaryPrimitives.ReadUInt32BigEndian(box[8..]) & 0xFFFFFF;
                    var version = box[8];
                    if (t == "tfhd")
                    {
                        var at = 16;
                        if ((flags & 0x01) != 0)
                        {
                            baseOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(box[at..]);
                            at += 8;
                        }

                        if ((flags & 0x02) != 0)
                        {
                            at += 4;
                        }

                        if ((flags & 0x08) != 0)
                        {
                            defaultDuration = BinaryPrimitives.ReadUInt32BigEndian(box[at..]);
                            at += 4;
                        }

                        if ((flags & 0x10) != 0)
                        {
                            defaultSize = BinaryPrimitives.ReadUInt32BigEndian(box[at..]);
                        }
                    }
                    else if (t == "tfdt")
                    {
                        baseTime = version == 1
                            ? (long)BinaryPrimitives.ReadUInt64BigEndian(box[12..])
                            : BinaryPrimitives.ReadUInt32BigEndian(box[12..]);
                    }
                    else if (t == "trun")
                    {
                        var count = BinaryPrimitives.ReadUInt32BigEndian(box[12..]);
                        var at = 16;
                        long dataOffset = 0;
                        if ((flags & 0x01) != 0)
                        {
                            dataOffset = BinaryPrimitives.ReadInt32BigEndian(box[at..]);
                            at += 4;
                        }

                        if ((flags & 0x04) != 0)
                        {
                            at += 4;
                        }

                        var sample = (baseOffset ?? moofStart) + dataOffset;
                        var time = baseTime;
                        for (var i = 0; i < count; i++)
                        {
                            var dur = defaultDuration;
                            var len = defaultSize;
                            if ((flags & 0x100) != 0)
                            {
                                dur = BinaryPrimitives.ReadUInt32BigEndian(box[at..]);
                                at += 4;
                            }

                            if ((flags & 0x200) != 0)
                            {
                                len = BinaryPrimitives.ReadUInt32BigEndian(box[at..]);
                                at += 4;
                            }

                            if ((flags & 0x400) != 0)
                            {
                                at += 4;
                            }

                            if ((flags & 0x800) != 0)
                            {
                                at += 4;
                            }

                            if (len > 0 && sample + len <= data.Length)
                            {
                                _frames.Add(((double)time / timescale, data.Slice((int)sample, (int)len).ToArray()));
                            }

                            sample += len;
                            time += dur;
                        }

                        baseTime = time;
                    }
                }
            }
        }

        private static List<(string Type, int Start, int Size)> Boxes(ReadOnlySpan<byte> parent, int offset)
        {
            var list = new List<(string, int, int)>();
            var pos = offset;
            while (pos + 8 <= parent.Length)
            {
                var size = (int)BinaryPrimitives.ReadUInt32BigEndian(parent[pos..]);
                if (size < 8 || pos + size > parent.Length)
                {
                    break;
                }

                list.Add((System.Text.Encoding.ASCII.GetString(parent.Slice(pos + 4, 4)), pos, size));
                pos += size;
            }

            return list;
        }

        /// <summary>
        /// The frames that start at or after <paramref name="from"/> and before <paramref name="to"/> seconds, as
        /// MPEG-TS (PAT, PMT and one ADTS frame per PES), the first one stamped <paramref name="ptsAtFrom"/>.
        /// </summary>
        public byte[]? ToTs(double from, double to, long ptsAtFrom)
        {
            var picked = _frames.Where(f => f.Time >= from - 0.0005 && f.Time < to - 0.0005).ToList();
            if (picked.Count == 0)
            {
                return null;
            }

            using var ms = new MemoryStream();
            WritePat(ms);
            WritePmt(ms);
            foreach (var (time, data) in picked)
            {
                var pts = (ptsAtFrom + (long)Math.Round((time - from) * 90000)) & 0x1FFFFFFFFL;
                WritePes(ms, Adts(data), pts);
            }

            return ms.ToArray();
        }

        private byte[] Adts(byte[] frame)
        {
            var len = frame.Length + 7;
            var h = new byte[len];
            h[0] = 0xFF;
            h[1] = 0xF1;
            h[2] = (byte)(((_config.ObjectType - 1) << 6) | (_config.FrequencyIndex << 2) | (_config.Channels >> 2));
            h[3] = (byte)(((_config.Channels & 3) << 6) | (len >> 11));
            h[4] = (byte)((len >> 3) & 0xFF);
            h[5] = (byte)(((len & 7) << 5) | 0x1F);
            h[6] = 0xFC;
            frame.CopyTo(h, 7);
            return h;
        }

        private void WritePes(Stream output, byte[] payload, long pts)
        {
            var pes = new byte[14 + payload.Length];
            pes[2] = 0x01;
            pes[3] = 0xC0;
            var pesLen = 8 + payload.Length;
            pes[4] = (byte)(pesLen >> 8);
            pes[5] = (byte)pesLen;
            pes[6] = 0x80;
            pes[7] = 0x80;
            pes[8] = 5;
            pes[9] = (byte)(0x21 | ((pts >> 29) & 0x0E));
            pes[10] = (byte)(pts >> 22);
            pes[11] = (byte)(0x01 | ((pts >> 14) & 0xFE));
            pes[12] = (byte)(pts >> 7);
            pes[13] = (byte)(0x01 | ((pts << 1) & 0xFE));
            payload.CopyTo(pes, 14);

            var at = 0;
            var first = true;
            while (at < pes.Length)
            {
                var packet = new byte[188];
                packet[0] = 0x47;
                packet[1] = (byte)((first ? 0x40 : 0) | (AudioPid >> 8));
                packet[2] = AudioPid & 0xFF;
                var left = pes.Length - at;
                if (left >= 184)
                {
                    packet[3] = (byte)(0x10 | _cc);
                    Array.Copy(pes, at, packet, 4, 184);
                    at += 184;
                }
                else
                {
                    // Pad the last packet with an adaptation field.
                    var stuff = 184 - left;
                    packet[3] = (byte)(0x30 | _cc);
                    packet[4] = (byte)(stuff - 1);
                    if (stuff > 1)
                    {
                        packet[5] = 0x00;
                        for (var i = 6; i < 4 + stuff; i++)
                        {
                            packet[i] = 0xFF;
                        }
                    }

                    Array.Copy(pes, at, packet, 4 + stuff, left);
                    at += left;
                }

                _cc = (byte)((_cc + 1) & 0x0F);
                first = false;
                output.Write(packet);
            }
        }

        private static void WritePat(Stream output)
        {
            byte[] section = { 0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01, (byte)(0xE0 | (PmtPid >> 8)), PmtPid & 0xFF };
            WriteSection(output, 0, section);
        }

        private static void WritePmt(Stream output)
        {
            byte[] section =
            {
                0x02, 0xB0, 0x12, 0x00, 0x01, 0xC1, 0x00, 0x00,
                (byte)(0xE0 | (AudioPid >> 8)), AudioPid & 0xFF, 0xF0, 0x00,
                0x0F, (byte)(0xE0 | (AudioPid >> 8)), AudioPid & 0xFF, 0xF0, 0x00
            };
            WriteSection(output, PmtPid, section);
        }

        private static void WriteSection(Stream output, int pid, byte[] section)
        {
            var packet = new byte[188];
            Array.Fill(packet, (byte)0xFF);
            packet[0] = 0x47;
            packet[1] = (byte)(0x40 | (pid >> 8));
            packet[2] = (byte)pid;
            packet[3] = 0x10;
            packet[4] = 0x00;
            section.CopyTo(packet, 5);
            var crc = TsRemapper.Crc32Mpeg(section);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(5 + section.Length), crc);
            output.Write(packet);
        }
    }
}
