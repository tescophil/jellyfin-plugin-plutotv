using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.PlutoTV.Configuration;
using Jellyfin.Plugin.PlutoTV.Models;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Decides whether a channel really plays. Steps, cheapest first:
/// 1) master playlist is valid HLS, 2) media playlist has segments and is live,
/// 3) the newest segment downloads and is real MPEG-TS / fMP4 data,
/// 4) optionally ffmpeg decodes a few video frames.
/// </summary>
public class HealthChecker
{
    private static readonly Regex Bandwidth = new(@"BANDWIDTH=(\d+)", RegexOptions.Compiled);
    private static readonly Regex KeyUri = new("URI=\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex IvAttr = new("IV=0x([0-9A-Fa-f]+)", RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpFactory;
    private readonly PlutoClient _client;
    private readonly IMediaEncoder _encoder;
    private readonly ILogger<HealthChecker> _logger;

    public HealthChecker(
        IHttpClientFactory httpFactory, PlutoClient client, IMediaEncoder encoder, ILogger<HealthChecker> logger)
    {
        _httpFactory = httpFactory;
        _client = client;
        _encoder = encoder;
        _logger = logger;
    }

    /// <summary>Removes the session token from any message before it is stored or shown.</summary>
    public static string Sanitize(string message) =>
        Regex.Replace(message, "jwt=[^&\\s\"']+", "jwt=...");

    private static string Head(string text) =>
        Sanitize(text.Length > 1200 ? text[..1200] + " ..." : text);

    private sealed class StepException : Exception
    {
        public StepException(string message) : base(message)
        {
        }
    }

    public async Task<(bool Ok, string? Error)> CheckAsync(
        PlutoChannel channel, PlutoSession session, PluginConfiguration cfg, CancellationToken ct,
        StringBuilder? trace = null)
    {
        var url = _client.BuildStreamUrl(session, channel.PlutoId);
        try
        {
            var http = _httpFactory.CreateClient(NamedClient.Default);

            var (masterText, masterUri) = await GetTextAsync(http, url, "master playlist", ct).ConfigureAwait(false);
            trace?.AppendLine("MASTER " + Sanitize(masterUri.ToString())).AppendLine(Head(masterText));
            if (!masterText.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
            {
                return (false, "master playlist is not HLS");
            }

            var mediaText = masterText;
            var mediaUri = masterUri;
            if (masterText.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                var variant = PickVariant(masterText, masterUri);
                if (variant == null)
                {
                    return (false, "no variants in master playlist");
                }

                (mediaText, mediaUri) = await GetTextAsync(http, variant.ToString(), "media playlist", ct)
                    .ConfigureAwait(false);
            }

            trace?.AppendLine("MEDIA " + Sanitize(mediaUri.ToString())).AppendLine(Head(mediaText));
            var lines = mediaText.Split('\n').Select(l => l.Trim()).ToList();
            var segments = lines.Where(l => l.Length > 0 && l[0] != '#').ToList();
            if (segments.Count == 0)
            {
                return (false, "playlist has no segments");
            }

            if (cfg.TreatEndlistAsFailure && lines.Any(l => l.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal)))
            {
                return (false, "playlist is finished (slate / not live)");
            }

            // Pluto encrypts most clips with AES-128. Fetch the key, decrypt the start of the newest segment
            // ourselves and read the MPEG-TS tables to confirm a real video stream is flowing.
            string? keyLine = null;
            long mediaSequence = 0;
            foreach (var line in lines)
            {
                if (line.StartsWith("#EXT-X-KEY", StringComparison.Ordinal))
                {
                    keyLine = line;
                }
                else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
                {
                    long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..], out mediaSequence);
                }
            }

            var encrypted = keyLine != null && !keyLine.Contains("METHOD=NONE", StringComparison.Ordinal);
            byte[]? key = null;
            byte[]? iv = null;
            if (encrypted && keyLine!.Contains("METHOD=AES-128", StringComparison.Ordinal))
            {
                var keyMatch = KeyUri.Match(keyLine);
                if (keyMatch.Success)
                {
                    var (keyError, keyBytes) = await FetchKeyAsync(http, new Uri(mediaUri, keyMatch.Groups[1].Value), ct)
                        .ConfigureAwait(false);
                    trace?.AppendLine("KEY " + Sanitize(keyMatch.Groups[1].Value) + " -> " + (keyError ?? "ok"));
                    if (keyError != null)
                    {
                        return (false, keyError);
                    }

                    key = keyBytes;
                    iv = ParseIv(keyLine, mediaSequence + segments.Count - 1);
                }
            }

            var segmentUri = new Uri(mediaUri, segments[^1]);
            var (segmentError, segmentInfo) = await ProbeSegmentAsync(http, segmentUri, encrypted, key, iv, ct).ConfigureAwait(false);
            trace?.AppendLine("SEGMENT " + Sanitize(segmentUri.ToString())).AppendLine(segmentInfo);
            if (segmentError != null)
            {
                return (false, segmentError);
            }

            if (cfg.DeepCheckWithFfmpeg)
            {
                var ffmpegError = await FfmpegCheckAsync(url, ct).ConfigureAwait(false);
                if (ffmpegError != null)
                {
                    return (false, ffmpegError);
                }
            }

            return (true, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "timed out");
        }
        catch (StepException ex)
        {
            return (false, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or UriFormatException or IOException)
        {
            return (false, "network error: " + ex.Message);
        }
    }

    private static async Task<(string Text, Uri FinalUri)> GetTextAsync(
        HttpClient http, string url, string step, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", PlutoClient.UserAgent);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new StepException($"HTTP {(int)resp.StatusCode} fetching {step}");
        }

        var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        return (text, resp.RequestMessage?.RequestUri ?? new Uri(url));
    }

    private static Uri? PickVariant(string master, Uri baseUri)
    {
        var lines = master.Split('\n').Select(l => l.Trim()).ToList();
        Uri? best = null;
        long bestBandwidth = long.MaxValue;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                continue;
            }

            var m = Bandwidth.Match(lines[i]);
            var bw = m.Success && long.TryParse(m.Groups[1].Value, out var parsed) ? parsed : long.MaxValue - 1;
            for (var j = i + 1; j < lines.Count; j++)
            {
                if (lines[j].Length == 0 || lines[j][0] == '#')
                {
                    continue;
                }

                if (bw < bestBandwidth || best == null)
                {
                    best = new Uri(baseUri, lines[j]);
                    bestBandwidth = bw;
                }

                break;
            }
        }

        return best;
    }

    private static async Task<(string? Error, byte[]? Key)> FetchKeyAsync(HttpClient http, Uri keyUri, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var req = new HttpRequestMessage(HttpMethod.Get, keyUri);
        req.Headers.TryAddWithoutValidation("User-Agent", PlutoClient.UserAgent);
        using var resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return ($"HTTP {(int)resp.StatusCode} fetching encryption key", null);
        }

        var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
        return bytes.Length == 16 ? (null, bytes) : ($"encryption key is {bytes.Length} bytes", null);
    }

    /// <summary>HLS AES-128: explicit IV if given, otherwise the segment's media sequence number.</summary>
    private static byte[] ParseIv(string keyLine, long sequence)
    {
        var m = IvAttr.Match(keyLine);
        if (m.Success)
        {
            var hex = m.Groups[1].Value;
            if (hex.Length > 32)
            {
                hex = hex[^32..];
            }

            return Convert.FromHexString(hex.PadLeft(32, '0'));
        }

        var iv = new byte[16];
        for (var i = 0; i < 8; i++)
        {
            iv[15 - i] = (byte)((sequence >> (8 * i)) & 0xFF);
        }

        return iv;
    }

    private static async Task<(string? Error, string Info)> ProbeSegmentAsync(
        HttpClient http, Uri segment, bool encrypted, byte[]? key, byte[]? iv, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var req = new HttpRequestMessage(HttpMethod.Get, segment);
        req.Headers.TryAddWithoutValidation("User-Agent", PlutoClient.UserAgent);
        req.Headers.Range = new RangeHeaderValue(0, 65535);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return ($"HTTP {(int)resp.StatusCode} fetching segment", $"status {(int)resp.StatusCode}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        var buffer = new byte[65536];
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), cts.Token).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        var info = $"status {(int)resp.StatusCode}, {total} bytes, content-type {resp.Content.Headers.ContentType}, "
                   + $"first bytes {Convert.ToHexString(buffer, 0, Math.Min(total, 24))}";
        if (total < 377)
        {
            return ("segment is empty or too small", info);
        }

        var data = buffer;
        var length = total;
        if (encrypted)
        {
            if (key == null || iv == null)
            {
                return total >= 1024
                    ? (null, info + " (encrypted with an unsupported method; not verified)")
                    : ("segment is empty or too small", info);
            }

            length = total - (total % 16);
            using var aes = Aes.Create();
            aes.Key = key;
            data = aes.DecryptCbc(buffer.AsSpan(0, length), iv, PaddingMode.None);
            info += $"; decrypted first bytes {Convert.ToHexString(data, 0, 16)}";
        }

        var ts = AnalyzeTs(data, length);
        if (ts.Found)
        {
            return (ts.Error, info + "; " + ts.Summary);
        }

        var box = Encoding.ASCII.GetString(data, 4, 4);
        if (box is "ftyp" or "styp" or "moof" or "moov" or "sidx" or "emsg")
        {
            return (null, info);
        }

        return (encrypted ? "segment did not decrypt to valid media" : "segment is not MPEG-TS/fMP4 media", info);
    }

    /// <summary>Reads PAT/PMT to find video streams, then checks video packets are actually present.</summary>
    private static (bool Found, string? Error, string Summary) AnalyzeTs(byte[] b, int length)
    {
        var start = FindTsSync(b, length);
        if (start < 0)
        {
            return (false, null, "no TS sync");
        }

        var pmtPids = new HashSet<int>();
        var videoPids = new HashSet<int>();
        var videoPackets = 0;
        var pmtSeen = false;

        for (var o = start; o + 188 <= length; o += 188)
        {
            if (b[o] != 0x47)
            {
                break;
            }

            var pusi = (b[o + 1] & 0x40) != 0;
            var pid = ((b[o + 1] & 0x1F) << 8) | b[o + 2];
            var afc = (b[o + 3] >> 4) & 3;
            var p = o + 4;
            if ((afc & 2) != 0)
            {
                p += 1 + b[o + 4];
            }

            var end = o + 188;
            if ((afc & 1) == 0 || p >= end)
            {
                continue;
            }

            if (pid == 0 && pusi)
            {
                ParsePat(b, p, end, pmtPids);
            }
            else if (pusi && pmtPids.Contains(pid))
            {
                pmtSeen = true;
                ParsePmt(b, p, end, videoPids);
            }
            else if (videoPids.Contains(pid))
            {
                videoPackets++;
            }
        }

        var summary = $"TS: pmt={pmtSeen}, video streams={videoPids.Count}, video packets={videoPackets}";
        if (!pmtSeen)
        {
            return (true, null, summary + " (no PMT in first 64 KB; accepted)");
        }

        if (videoPids.Count == 0)
        {
            return (true, "stream has no video (audio/data only)", summary);
        }

        return videoPackets == 0 ? (true, "no video data in segment", summary) : (true, null, summary);
    }

    private static void ParsePat(byte[] b, int p, int end, HashSet<int> pmtPids)
    {
        var t = p + 1 + b[p];
        if (t + 8 > end || b[t] != 0x00)
        {
            return;
        }

        var sectionLength = ((b[t + 1] & 0x0F) << 8) | b[t + 2];
        var sectionEnd = Math.Min(t + 3 + sectionLength - 4, end);
        for (var i = t + 8; i + 4 <= sectionEnd; i += 4)
        {
            var program = (b[i] << 8) | b[i + 1];
            if (program != 0)
            {
                pmtPids.Add(((b[i + 2] & 0x1F) << 8) | b[i + 3]);
            }
        }
    }

    private static void ParsePmt(byte[] b, int p, int end, HashSet<int> videoPids)
    {
        var t = p + 1 + b[p];
        if (t + 12 > end || b[t] != 0x02)
        {
            return;
        }

        var sectionLength = ((b[t + 1] & 0x0F) << 8) | b[t + 2];
        var sectionEnd = Math.Min(t + 3 + sectionLength - 4, end);
        var programInfo = ((b[t + 10] & 0x0F) << 8) | b[t + 11];
        var i = t + 12 + programInfo;
        while (i + 5 <= sectionEnd)
        {
            var streamType = b[i];
            var pid = ((b[i + 1] & 0x1F) << 8) | b[i + 2];
            var esInfo = ((b[i + 3] & 0x0F) << 8) | b[i + 4];
            if (streamType is 0x01 or 0x02 or 0x10 or 0x1B or 0x24 or 0x42)
            {
                videoPids.Add(pid);
            }

            i += 5 + esInfo;
        }
    }

    private static int FindTsSync(byte[] b, int length)
    {
        var limit = Math.Min(length - 376, 4096);
        for (var o = 0; o < limit; o++)
        {
            if (b[o] == 0x47 && b[o + 188] == 0x47 && b[o + 376] == 0x47)
            {
                return o;
            }
        }

        return -1;
    }

    private async Task<string?> FfmpegCheckAsync(string url, CancellationToken ct)
    {
        var path = _encoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = path,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in new[]
                 {
                     "-hide_banner", "-nostdin", "-loglevel", "info", "-stats", "-rw_timeout", "15000000",
                     "-user_agent", PlutoClient.UserAgent, "-i", url,
                     "-t", "6", "-an", "-sn", "-dn", "-f", "null",
                     OperatingSystem.IsWindows() ? "NUL" : "/dev/null"
                 })
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not start ffmpeg for deep check; skipping");
            return null;
        }

        var stderr = proc.StandardError.ReadToEndAsync(ct);
        _ = proc.StandardOutput.ReadToEndAsync(ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(true);
            }
            catch (InvalidOperationException)
            {
            }

            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return "ffmpeg timed out";
        }

        var text = await stderr.ConfigureAwait(false);
        var frames = 0;
        var matches = Regex.Matches(text, @"frame=\s*(\d+)");
        if (matches.Count > 0)
        {
            int.TryParse(matches[^1].Groups[1].Value, out frames);
        }

        if (proc.ExitCode == 0 && frames > 0)
        {
            return null;
        }

        var all = text
            .Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("frame=", StringComparison.Ordinal))
            .ToList();
        var causes = all.Where(l => Regex.IsMatch(
            l, @"error|fail|invalid|unable|could not|denied|forbidden|not found|\[hls|\[https?", RegexOptions.IgnoreCase));
        var detail = Sanitize(string.Join(" | ", causes.Take(4).Concat(all.TakeLast(2)).Distinct()));
        detail = Regex.Replace(detail, "0x[0-9a-fA-F]{6,}", "0x..");
        if (detail.Length > 300)
        {
            detail = detail[..300];
        }

        return $"no decodable video (exit {proc.ExitCode}, {frames} frames): {detail}";
    }
}
