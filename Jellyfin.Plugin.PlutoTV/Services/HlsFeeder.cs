using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Follows a live Pluto HLS playlist itself: downloads each new segment, decrypts it (Pluto uses AES-128, with
/// different keys for programmes and ads) and writes it, remapped by <see cref="TsRemapper"/>, as one continuous
/// MPEG-TS byte stream. ffmpeg then reads that stream instead of the playlist.
/// </summary>
public sealed partial class HlsFeeder
{
    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly string _label;
    private readonly string? _captureDir;
    private readonly Dictionary<string, byte[]> _keys = new();
    private bool _inAd;
    private bool _filling;
    private string? _audioUrl;
    private Playlist? _audioList;
    private long _audioNext = long.MinValue;

    // The master playlist's other quality levels, lowest first: where sound is looked for when a segment of the
    // followed level has none.
    private List<string> _otherVariants = new();
    private long? _soundPiece;
    private string? _soundUrl;
    private bool _soundMissing;
    private DashAdSound? _dash;
    private (long Piece, string Ad)? _dashPiece;
    private bool _dashFailed;
    private bool _dashAnnounced;
    private double _dashAt;
    private long _dashShift;
    private long _lastInput = Environment.TickCount64;
    private volatile string _stage = "starting";

    /// <summary>What the feeder is doing right now, for the watchdog's log.</summary>
    public string Stage => _stage;

    /// <summary>When a segment was last written to ffmpeg (Environment.TickCount64).</summary>
    public long LastInput => Interlocked.Read(ref _lastInput);

    private void SetStage(string stage) => _stage = stage;

    /// <summary>
    /// True for ad segments: Pluto's usual ad clips (<c>..._ad/</c> in the path) and the ones it packages on the
    /// fly from MP4 (<c>id3(p=clik,...)</c> in the path).
    /// </summary>
    public static bool IsAd(Uri uri) =>
        uri.AbsolutePath.Contains("_ad/", StringComparison.OrdinalIgnoreCase)
        || uri.OriginalString.Contains("p=clik", StringComparison.OrdinalIgnoreCase)
        || uri.OriginalString.Contains("p%3Dclik", StringComparison.OrdinalIgnoreCase);

    /// <param name="captureDir">When set, every decrypted segment, playlist and a per-segment log are saved here
    /// for troubleshooting.</param>
    public HlsFeeder(HttpClient http, ILogger logger, string label, string? captureDir = null)
    {
        _http = http;
        _logger = logger;
        _label = label;
        _captureDir = captureDir;
        if (_captureDir != null)
        {
            Directory.CreateDirectory(_captureDir);
        }
    }

    private const int CaptureLimit = 900;

    private const int PlaylistTimeoutSeconds = 8;

    /// <summary>Tries at a playlist before starting over, whatever the error.</summary>
    private const int PlaylistMinTries = 3;

    /// <summary>
    /// How long to keep asking for the playlist of a stream that was playing while Pluto has trouble on its side.
    /// Pluto's servers have hiccups of a few seconds, and starting over on a new session can replay part of an ad.
    /// </summary>
    private static readonly TimeSpan PlaylistPatience = TimeSpan.FromSeconds(8);

    /// <summary>
    /// True for errors that can pass by themselves: a server error, too many requests, a timeout or a lost connection.
    /// Any other answer (403, 404, 410...) means the session is gone, and only a new one helps.
    /// </summary>
    private static bool MayPass(Exception ex) =>
        ex is not HttpRequestException { StatusCode: { } code } || (int)code >= 500 || (int)code is 408 or 429;

    private void Capture(string name, ReadOnlySpan<byte> data)
    {
        if (_captureDir == null || Segments >= CaptureLimit)
        {
            return;
        }

        try
        {
            using var f = new FileStream(Path.Join(_captureDir, name), FileMode.Append, FileAccess.Write);
            f.Write(data);
        }
        catch (IOException)
        {
        }
    }

    private static string Short(Uri uri) => uri.Host + uri.AbsolutePath;

    /// <summary>Segments written so far.</summary>
    public int Segments { get; private set; }

    [GeneratedRegex("BANDWIDTH=(\\d+)")]
    private static partial Regex BandwidthRx();

    [GeneratedRegex("URI=\"([^\"]+)\"")]
    private static partial Regex UriRx();

    [GeneratedRegex("METHOD=([A-Z0-9-]+)")]
    private static partial Regex MethodRx();

    [GeneratedRegex("IV=0[xX]([0-9a-fA-F]+)")]
    private static partial Regex IvRx();

    /// <summary>
    /// Writes segments to <paramref name="sink"/> until the playlist ends, it can no longer be read, or
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task RunAsync(string url, Stream sink, CancellationToken ct)
    {
        var remapper = new TsRemapper();
        long? next = null;
        var playlistFailures = 0;
        var failingSince = 0L;
        var skipped = false;

        while (!ct.IsCancellationRequested)
        {
            Playlist list;
            try
            {
                SetStage("fetching the playlist from Pluto");
                list = await LoadPlaylistAsync(url, ct).ConfigureAwait(false);
                url = list.Url;
                if (playlistFailures > 0)
                {
                    _logger.LogInformation("Pluto stream {Channel}: playlist readable again after {Count} failed tries", _label, playlistFailures);
                    Activity.Add(ActivityKind.Stream, "Pluto's playlist is readable again", _label);
                }

                playlistFailures = 0;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
            {
                Activity.Add(ActivityKind.Warning, "Playlist unreadable: " + HealthChecker.Sanitize(ex.Message), _label);
                if (++playlistFailures == 1)
                {
                    failingSince = Environment.TickCount64;
                    _logger.LogInformation("Pluto stream {Channel}: playlist unreadable ({Error}); trying again", _label, ex.Message);
                }

                // Only a stream that was already playing is worth the longer wait.
                var patient = next != null && MayPass(ex)
                    && Environment.TickCount64 - failingSince < PlaylistPatience.TotalMilliseconds;
                if (playlistFailures >= PlaylistMinTries && !patient)
                {
                    _logger.LogWarning(
                        "Pluto stream {Channel}: playlist still unreadable after {Count} tries ({Error}); starting over on a new session",
                        _label, playlistFailures, ex.Message);
                    Activity.Add(ActivityKind.Warning, "Playlist unreadable; starting over", _label);
                    return;
                }

                SetStage("waiting to try Pluto's playlist again");
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                continue;
            }

            if (list.Segments.Count == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                continue;
            }

            SetStage("fetching the sound playlist from Pluto");
            await RefreshAudioListAsync(ct).ConfigureAwait(false);

            // Start three segments from the live edge, like players do.
            next ??= list.Ended ? list.Segments[0].Sequence : list.Segments[Math.Max(0, list.Segments.Count - 3)].Sequence;

            // After a long wait on Pluto the segments we wanted may already have left its playlist: carry on from the
            // oldest one still there, and mark the join so the timestamps are stitched afresh.
            if (list.Segments[0].Sequence > next)
            {
                var lost = list.Segments[0].Sequence - next.Value;
                _logger.LogWarning("Pluto stream {Channel}: {Lost} segments left Pluto's playlist before they could be fetched; skipping them", _label, lost);
                Activity.Add(ActivityKind.Warning, $"Skipped {lost} segments that Pluto dropped while we waited", _label);
                next = list.Segments[0].Sequence;
                skipped = true;
            }

            Capture("playlists.txt", System.Text.Encoding.UTF8.GetBytes(
                $"==== {DateTime.UtcNow:O} {Short(new Uri(list.Url))}\n{list.Text}\n"));
            foreach (var seg in list.Segments.Where(s => s.Sequence >= next))
            {
                SetStage($"downloading segment {seg.Sequence}");
                var data = await DownloadSegmentAsync(seg, ct).ConfigureAwait(false);
                next = seg.Sequence + 1;
                var isAd = IsAd(seg.Uri);
                if (isAd != _inAd)
                {
                    _inAd = isAd;
                    _logger.LogInformation(
                        "Pluto stream {Channel}: {What} at segment {Seq} ({Uri})",
                        _label, isAd ? "ad break starts" : "programme resumes", seg.Sequence, Short(seg.Uri));
                    Activity.Add(ActivityKind.Ad, isAd ? "Ad break starts" : "Programme resumes", _label);
                }

                if (data == null)
                {
                    skipped = true;
                    continue;
                }

                // The matching piece of the separate sound track, if the channel has one: same media sequence.
                byte[]? audioData = null;
                if (_audioUrl != null)
                {
                    var nextSeg = list.Segments.FirstOrDefault(s => s.Sequence == seg.Sequence + 1);
                    for (var tries = 0; tries < 3 && !AudioCovers(seg); tries++)
                    {
                        SetStage($"waiting for the sound of segment {seg.Sequence} to appear in Pluto's sound playlist");
                        // The sound playlist can lag the picture one by a segment: look again rather than fill with silence.
                        await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                        await RefreshAudioListAsync(ct).ConfigureAwait(false);
                    }

                    SetStage($"downloading the sound of segment {seg.Sequence}");
                    audioData = await DownloadAudioAsync(PickAudio(seg, nextSeg), ct).ConfigureAwait(false);
                }

                // Pluto's on-the-fly ("clik") ads come with picture only in HLS, on every quality level; the DASH
                // version of the same session carries their sound. Other ads without sound: try the other levels.
                var soundFromOtherLevel = false;
                var soundName = "audio";
                if (_audioUrl == null && !TsRemapper.HasAudioTrack(data))
                {
                    var adId = DashAdSound.ClikId(seg.Uri);
                    if (adId != null && _dash != null)
                    {
                        audioData = await FindDashSoundAsync(seg, adId, data, ct).ConfigureAwait(false);
                        soundName = "sound-from-dash";
                    }
                    else if (adId == null && _otherVariants.Count > 0)
                    {
                        audioData = await FindSoundElsewhereAsync(seg, ct).ConfigureAwait(false);
                        soundName = "sound-from-other-level";
                    }

                    soundFromOtherLevel = audioData != null;
                }

                SetStage($"stitching segment {seg.Sequence}");

                var silenceBefore = remapper.SilenceFilled;
                remapper.BeginSegment(seg.Discontinuity || skipped);
                skipped = false;
                using (var buffer = new MemoryStream(data.Length))
                {
                    remapper.Process(data, audioData, buffer, soundFromOtherLevel);
                    buffer.Position = 0;
                    Capture($"{seg.Sequence:D10}{(isAd ? "-ad" : string.Empty)}.ts", data);
                    if (audioData != null)
                    {
                        Capture($"{seg.Sequence:D10}-{soundName}.ts", audioData);
                    }

                    Capture("feed.ts", buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
                    Capture("segments.log", System.Text.Encoding.UTF8.GetBytes(
                        $"{DateTime.UtcNow:O} seq {seg.Sequence} {(isAd ? "AD " : "PRG")} {data.Length} bytes in, {buffer.Length} out, "
                        + $"{seg.Method} key {(seg.KeyUri == null ? "-" : Short(seg.KeyUri))}, {remapper.Describe()}{(remapper.LastJoin is { } j ? ", " + j : string.Empty)}, {Short(seg.Uri)}\n"));
                    var silence = remapper.SilenceFilled - silenceBefore;
                    if (silence > 0 && !_filling)
                    {
                        _logger.LogInformation(
                            "Pluto stream {Channel}: segment {Seq} has no sound; filling with silence (sound track in segment: {HasTrack}, other quality levels: {Levels}, separate sound: {Separate})",
                            _label, seg.Sequence, TsRemapper.HasAudioTrack(data), _otherVariants.Count, _audioUrl != null);
                        Activity.Add(ActivityKind.Silence, $"Segment {seg.Sequence} has no sound; filling with silence", _label);
                    }

                    if (silence <= 0 && _filling)
                    {
                        Activity.Add(ActivityKind.Silence, "Sound is back", _label);
                    }

                    _filling = silence > 0;
                    if (remapper.LastJoin is { } join)
                    {
                        // A join that had to close a real gap between audio and video is worth seeing in the log.
                        _logger.Log(
                            Math.Abs(remapper.LastJoinSkew) >= 0.5 ? LogLevel.Information : LogLevel.Debug,
                            "Pluto stream {Channel}: segment {Seq}: {Join}", _label, seg.Sequence, join);
                        Activity.Add(ActivityKind.Join, "Stitched next piece: " + join, _label);
                    }
                    else if (_inAd || remapper.Realignments > 0)
                    {
                        _logger.LogDebug("Pluto stream {Channel}: segment {Seq}: {Info}", _label, seg.Sequence, remapper.Describe());
                    }

                    SetStage($"writing segment {seg.Sequence} to ffmpeg");
                    await buffer.CopyToAsync(sink, ct).ConfigureAwait(false);
                }

                await sink.FlushAsync(ct).ConfigureAwait(false);
                Interlocked.Exchange(ref _lastInput, Environment.TickCount64);
                Segments++;
            }

            if (list.Ended)
            {
                _logger.LogInformation("Pluto stream {Channel}: playlist ended", _label);
                Activity.Add(ActivityKind.Warning, "Pluto's playlist ended", _label);
                return;
            }

            // Poll at half the segment length, as the HLS spec suggests.
            var wait = Math.Clamp(list.TargetDuration / 2.0, 1, 6);
            SetStage($"waiting for Pluto to add segment {next} to the playlist");
            await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
        }
    }

    private async Task<string> GetTextAsync(string url, CancellationToken ct) =>
        (await GetTextAndUriAsync(url, ct).ConfigureAwait(false)).Text;

    /// <summary>The playlist text and the address it finally came from, after any redirect, which relative
    /// addresses inside it are resolved against.</summary>
    private async Task<(string Text, string Url)> GetTextAndUriAsync(string url, CancellationToken ct, int timeoutSeconds = 15)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", PlutoClient.UserAgent);
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        return (text, resp.RequestMessage?.RequestUri?.ToString() ?? url);
    }

    private async Task<Playlist> LoadPlaylistAsync(string url, CancellationToken ct)
    {
        // A live playlist is a few hundred bytes: if Pluto hasn't sent it in 8s, asking again beats waiting longer.
        var (text, finalUrl) = await GetTextAndUriAsync(url, ct, PlaylistTimeoutSeconds).ConfigureAwait(false);
        if (text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
        {
            url = finalUrl;
            // A master playlist: follow its highest-bandwidth variant from now on, and its separate sound track
            // if the channel has one.
            Capture("playlists.txt", System.Text.Encoding.UTF8.GetBytes($"==== {DateTime.UtcNow:O} MASTER {Short(new Uri(url))}\n{text}\n"));
            var masterUri = new Uri(url);
            var (variant, audio) = PickVariantAndAudio(text, masterUri);
            url = variant ?? throw new IOException("master playlist has no usable variant");
            _otherVariants = ListVariants(text, masterUri)
                .Where(v => !string.Equals(v, variant, StringComparison.Ordinal))
                .ToList();
            _audioUrl = audio;
            if (_dash == null && DashAdSound.DashUrl(masterUri.OriginalString) != null)
            {
                _dash = new DashAdSound(_http, masterUri.OriginalString);
            }

            _logger.LogInformation(
                "Pluto stream {Channel}: following {Variant}; {Count} other quality levels kept for ads without sound",
                _label, Short(new Uri(url)), _otherVariants.Count);
            if (audio != null)
            {
                _logger.LogInformation("Pluto stream {Channel}: sound is a separate track; following both", _label);
                Activity.Add(ActivityKind.Stream, "Sound is a separate track; following both", _label);
            }

            text = await GetTextAsync(url, ct).ConfigureAwait(false);
        }

        return Parse(text, new Uri(url));
    }


    // How far a sound segment's start may sit before its picture segment's and still belong to it.
    private static readonly TimeSpan PairSlack = TimeSpan.FromSeconds(0.25);

    private static bool Timed(Segment s) => s.Start != null;

    /// <summary>True when the sound playlist already reaches past the end of <paramref name="video"/>.</summary>
    private bool AudioCovers(Segment video)
    {
        if (_audioList == null || _audioList.Segments.Count == 0)
        {
            return false;
        }

        var last = _audioList.Segments[^1];
        if (!Timed(video) || !Timed(last))
        {
            return last.Sequence >= video.Sequence;
        }

        return last.Piece > video.Piece
               || (last.Piece == video.Piece && last.Start!.Value.AddSeconds(last.Duration) >= video.Start!.Value.AddSeconds(video.Duration) - PairSlack);
    }

    /// <summary>
    /// The sound segments that go with <paramref name="video"/>. The two playlists don't always number their
    /// segments alike (the sound one can split a segment in two at the end of a programme, and from then on its
    /// numbers run one ahead), so they are paired by piece and by time when the playlists give times.
    /// </summary>
    private List<Segment> PickAudio(Segment video, Segment? nextVideo)
    {
        var all = _audioList?.Segments ?? new List<Segment>();
        if (!Timed(video) || all.Count == 0 || !all.All(Timed))
        {
            return all.Where(a => a.Sequence == video.Sequence).ToList();
        }

        var from = video.Start!.Value - PairSlack;
        var until = nextVideo is { Start: not null }
            ? (nextVideo.Piece == video.Piece ? nextVideo.Start.Value - PairSlack : DateTimeOffset.MaxValue)
            : video.Start.Value.AddSeconds(video.Duration) - PairSlack;
        var picked = all
            .Where(a => a.Sequence >= _audioNext && a.Piece == video.Piece && a.Start >= from && a.Start < until)
            .OrderBy(a => a.Sequence)
            .ToList();
        if (picked.Count > 0)
        {
            _audioNext = picked[^1].Sequence + 1;
        }

        return picked;
    }

    private async Task<byte[]?> DownloadAudioAsync(List<Segment> segments, CancellationToken ct)
    {
        if (segments.Count == 0)
        {
            return null;
        }

        using var joined = new MemoryStream();
        foreach (var seg in segments)
        {
            if (await DownloadSegmentAsync(seg, ct).ConfigureAwait(false) is { } part)
            {
                joined.Write(part);
            }
        }

        return joined.Length == 0 ? null : joined.ToArray();
    }

    private async Task RefreshAudioListAsync(CancellationToken ct)
    {
        if (_audioUrl == null)
        {
            return;
        }

        try
        {
            _audioList = Parse(await GetTextAsync(_audioUrl, ct).ConfigureAwait(false), new Uri(_audioUrl));
            Capture("playlists.txt", System.Text.Encoding.UTF8.GetBytes(
                $"==== {DateTime.UtcNow:O} {Short(new Uri(_audioList.Url))}\n{_audioList.Text}\n"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug("Pluto stream {Channel}: sound playlist unreadable ({Error})", _label, ex.Message);
            Activity.Add(ActivityKind.Warning, "Sound playlist unreadable: " + HealthChecker.Sanitize(ex.Message), _label);
        }
    }

    /// <summary>The highest-bandwidth variant, and the default audio rendition's playlist when sound is separate.</summary>
    public static (string? Video, string? Audio) PickVariantAndAudio(string master, Uri baseUri)
    {
        var lines = master.Split('\n').Select(l => l.Trim()).ToList();
        string? video = null, group = null;
        var best = -1L;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                continue;
            }

            var m = Regex.Match(lines[i], @"(?<![A-Z-])BANDWIDTH=(\d+)");
            var bw = m.Success && long.TryParse(m.Groups[1].Value, out var parsed) ? parsed : 0;
            var uri = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && l[0] != '#');
            if (uri != null && bw > best)
            {
                best = bw;
                video = new Uri(baseUri, uri).ToString();
                var g = Regex.Match(lines[i], "AUDIO=\"([^\"]+)\"");
                group = g.Success ? g.Groups[1].Value : null;
            }
        }

        var renditions = lines
            .Where(l => l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal) && l.Contains("TYPE=AUDIO", StringComparison.Ordinal))
            .Select(l => (Line: l, Uri: UriRx().Match(l)))
            .Where(r => r.Uri.Success)
            .Where(r => group == null || r.Line.Contains($"GROUP-ID=\"{group}\"", StringComparison.Ordinal))
            .ToList();
        var pick = renditions.FirstOrDefault(r => r.Line.Contains("DEFAULT=YES", StringComparison.Ordinal));
        if (pick.Line == null && renditions.Count > 0)
        {
            pick = renditions[0];
        }

        return (video, pick.Line == null ? null : new Uri(baseUri, pick.Uri.Groups[1].Value).ToString());
    }

    /// <summary>Every variant (quality level) in a master playlist, lowest bandwidth first.</summary>
    public static List<string> ListVariants(string master, Uri baseUri)
    {
        var lines = master.Split('\n').Select(l => l.Trim()).ToList();
        var variants = new List<(long Bandwidth, string Url)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                continue;
            }

            var m = Regex.Match(lines[i], @"(?<![A-Z-])BANDWIDTH=(\d+)");
            var bw = m.Success && long.TryParse(m.Groups[1].Value, out var parsed) ? parsed : 0;
            var uri = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && l[0] != '#');
            if (uri != null)
            {
                variants.Add((bw, new Uri(baseUri, uri).ToString()));
            }
        }

        return variants.OrderBy(v => v.Bandwidth).Select(v => v.Url).Distinct().ToList();
    }

    /// <summary>
    /// For a segment that has picture but no sound track: the same segment from another quality level of the same
    /// stream, if one has sound. Pluto's on-the-fly ads (<c>id3(p=clik...)</c>) have been seen with picture only on
    /// the top level, while players that start on a lower level play them with sound. Within one piece the level
    /// that worked is reused, and a piece no level has sound for is not searched again.
    /// </summary>
    private async Task<byte[]?> FindSoundElsewhereAsync(Segment seg, CancellationToken ct)
    {
        if (_soundPiece != seg.Piece)
        {
            _soundPiece = seg.Piece;
            _soundUrl = null;
            _soundMissing = false;
        }

        if (_soundMissing)
        {
            return null;
        }

        var candidates = _soundUrl != null ? new List<string> { _soundUrl } : _otherVariants.Take(4).ToList();
        foreach (var variantUrl in candidates)
        {
            try
            {
                SetStage($"looking for the sound of segment {seg.Sequence} on another quality level");
                var other = Parse(await GetTextAsync(variantUrl, ct).ConfigureAwait(false), new Uri(variantUrl));
                Capture("playlists.txt", System.Text.Encoding.UTF8.GetBytes(
                    $"==== {DateTime.UtcNow:O} {Short(new Uri(other.Url))}\n{other.Text}\n"));

                // Levels of one Pluto session share segment numbers; fall back to the wall-clock start if not.
                var match = other.Segments.FirstOrDefault(s => s.Sequence == seg.Sequence)
                            ?? (seg.Start is { } start
                                ? other.Segments.FirstOrDefault(s => s.Start is { } t && Math.Abs((t - start).TotalSeconds) < 0.5)
                                : null);
                if (match == null)
                {
                    continue;
                }

                SetStage($"downloading the sound of segment {seg.Sequence} from another quality level");
                var data = await DownloadSegmentAsync(match, ct).ConfigureAwait(false);
                if (data != null && TsRemapper.HasAudioTrack(data))
                {
                    if (_soundUrl == null)
                    {
                        _logger.LogInformation(
                            "Pluto stream {Channel}: segment {Seq} has no sound on this quality level; using the sound from {Level}",
                            _label, seg.Sequence, Short(new Uri(variantUrl)));
                        Activity.Add(ActivityKind.Silence, $"Segment {seg.Sequence} has no sound here; taking it from another quality level", _label);
                    }

                    _soundUrl = variantUrl;
                    return data;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
            {
                _logger.LogDebug("Pluto stream {Channel}: other quality level unreadable ({Error})", _label, ex.Message);
            }
        }

        if (_soundUrl == null)
        {
            _soundMissing = true;
            _logger.LogInformation(
                "Pluto stream {Channel}: segment {Seq} has no sound on any of {Count} other quality levels; filling with silence",
                _label, seg.Sequence, candidates.Count);
            Activity.Add(ActivityKind.Silence, $"Segment {seg.Sequence}: no sound on {candidates.Count} other quality levels either", _label);
        }
        else
        {
            // The level that had sound for this piece no longer matches; search all of them again next time.
            _soundUrl = null;
        }

        return null;
    }

    /// <summary>
    /// The sound for one HLS segment of a clik ad, from the DASH version of the stream: the ad's sound cut to the
    /// segment's stretch of the ad and stamped to start with its picture. Null when DASH doesn't have the ad.
    /// </summary>
    private async Task<byte[]?> FindDashSoundAsync(Segment seg, string adId, byte[] data, CancellationToken ct)
    {
        if (_dashPiece != (seg.Piece, adId))
        {
            _dashPiece = (seg.Piece, adId);
            _dashFailed = false;
            _dashAnnounced = false;

            // Where in the ad this piece starts (the stream may have been joined part-way through it), and the
            // picture's timestamp there: the sound is laid on the picture's clock.
            _dashAt = (DashAdSound.IndexInAd(seg.Uri) ?? 0) * seg.Duration;
            if (TsRemapper.FirstVideoPts(data) is not { } v0)
            {
                _dashFailed = true;
                return null;
            }

            _dashShift = v0 - (long)Math.Round(_dashAt * 90000);
        }

        if (_dashFailed)
        {
            return null;
        }

        var from = _dashAt;
        var to = from + seg.Duration;
        _dashAt = to;
        try
        {
            SetStage($"fetching the sound of segment {seg.Sequence} from Pluto's DASH stream");
            var length = _dash!.Length(adId);
            if (length > 0 && to > length - 0.5)
            {
                // The ad's last segment: take every remaining frame.
                to = length + 1;
            }

            var ts = await _dash.GetAsync(adId, from, to, _dashShift + (long)Math.Round(from * 90000), ct).ConfigureAwait(false);
            if (ts == null && _dash.Length(adId) == 0)
            {
                _dashFailed = true;
                _logger.LogInformation(
                    "Pluto stream {Channel}: ad {Ad} (segment {Seq}) has no sound and isn't in Pluto's DASH stream; filling with silence",
                    _label, adId, seg.Sequence);
                Activity.Add(ActivityKind.Silence, $"Ad without sound not found in Pluto's DASH stream; filling with silence", _label);
                return null;
            }

            if (ts != null && !_dashAnnounced)
            {
                _dashAnnounced = true;
                _logger.LogInformation(
                    "Pluto stream {Channel}: ad {Ad} has no sound in HLS; using its sound from Pluto's DASH stream ({Length:0.0}s, from {From:0.0}s)",
                    _label, adId, _dash.Length(adId), from);
                Activity.Add(ActivityKind.Silence, "Ad has no sound here; taking it from Pluto's DASH stream", _label);
            }

            return ts;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or System.Xml.XmlException or FormatException && !ct.IsCancellationRequested)
        {
            _dashFailed = true;
            _logger.LogInformation(
                "Pluto stream {Channel}: couldn't get ad sound from Pluto's DASH stream ({Error}; {Url})", _label, ex.Message, _dash!.Where);
            Activity.Add(ActivityKind.Warning, "Couldn't get ad sound from Pluto's DASH stream: " + HealthChecker.Sanitize(ex.Message), _label);
            return null;
        }
    }

    /// <summary>Parses a media playlist. Public so it can be tested on its own.</summary>
    public static Playlist Parse(string text, Uri baseUri)
    {
        var list = new Playlist { Url = baseUri.ToString(), Text = text };
        long sequence = 0;
        var target = 6.0;
        string method = "NONE";
        Uri? keyUri = null;
        byte[]? iv = null;
        var discontinuity = false;
        long piece = 0;
        DateTimeOffset? start = null;
        double duration = 0;
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        var index = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                long.TryParse(line.AsSpan(22), NumberStyles.Integer, CultureInfo.InvariantCulture, out sequence);
            }
            else if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
            {
                double.TryParse(line.AsSpan(22), NumberStyles.Float, CultureInfo.InvariantCulture, out target);
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var m = MethodRx().Match(line);
                method = m.Success ? m.Groups[1].Value : "NONE";
                var u = UriRx().Match(line);
                keyUri = u.Success ? new Uri(baseUri, u.Groups[1].Value) : null;
                var v = IvRx().Match(line);
                iv = v.Success ? Convert.FromHexString(v.Groups[1].Value.PadLeft(32, '0')[^32..]) : null;
            }
            else if (line.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE:", StringComparison.Ordinal))
            {
                long.TryParse(line.AsSpan(30), NumberStyles.Integer, CultureInfo.InvariantCulture, out piece);
            }
            else if (line.StartsWith("#EXT-X-DISCONTINUITY", StringComparison.Ordinal))
            {
                discontinuity = true;
                piece++;
            }
            else if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.Ordinal))
            {
                start = DateTimeOffset.TryParse(line.AsSpan(25), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
                    ? t
                    : null;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var comma = line.IndexOf(',');
                double.TryParse(comma > 8 ? line.AsSpan(8, comma - 8) : line.AsSpan(8), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            }
            else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                list.Ended = true;
            }
            else if (line.Length > 0 && line[0] != '#')
            {
                list.Segments.Add(new Segment
                {
                    Sequence = sequence + index,
                    Uri = new Uri(baseUri, line),
                    Method = method,
                    KeyUri = keyUri,
                    Iv = iv,
                    Discontinuity = discontinuity,
                    Piece = piece,
                    Start = start,
                    Duration = duration
                });
                discontinuity = false;
                start = start?.AddSeconds(duration);
                duration = 0;
                index++;
            }
        }

        list.TargetDuration = target;
        return list;
    }

    private async Task<byte[]?> DownloadSegmentAsync(Segment seg, CancellationToken ct)
    {
        // Short attempts: a live segment normally arrives in a second or two, and the stream's watchdog restarts
        // ffmpeg after 15 seconds without data, so one hung request must not use up that time on its own.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var started = Environment.TickCount64;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                using var req = new HttpRequestMessage(HttpMethod.Get, seg.Uri);
                req.Headers.TryAddWithoutValidation("User-Agent", PlutoClient.UserAgent);
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var data = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                if (string.Equals(seg.Method, "AES-128", StringComparison.OrdinalIgnoreCase) && seg.KeyUri != null)
                {
                    var key = await GetKeyAsync(seg.KeyUri, ct).ConfigureAwait(false);
                    data = Decrypt(data, key, seg.Iv ?? SequenceIv(seg.Sequence));
                }

                var took = (Environment.TickCount64 - started) / 1000.0;
                if (took >= 5)
                {
                    Activity.Add(ActivityKind.Warning, FormattableString.Invariant($"Pluto was slow: {Path.GetFileName(seg.Uri.AbsolutePath)} took {took:0.0}s"), _label);
                }

                return data;
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or IOException or CryptographicException)
                                       && !ct.IsCancellationRequested)
            {
                var what = ex is TaskCanceledException ? "no answer in 8s" : HealthChecker.Sanitize(ex.Message);
                if (attempt == 1)
                {
                    Activity.Add(ActivityKind.Warning, $"Download failed ({what}): {Path.GetFileName(seg.Uri.AbsolutePath)}; trying again", _label);
                }

                if (attempt == 2)
                {
                    _logger.LogWarning(
                        "Pluto stream {Channel}: skipping a segment ({Error})", _label, HealthChecker.Sanitize(ex.Message));
                    Activity.Add(ActivityKind.Warning, "Skipping a segment: " + HealthChecker.Sanitize(ex.Message), _label);
                }
            }
        }

        return null;
    }

    private async Task<byte[]> GetKeyAsync(Uri uri, CancellationToken ct)
    {
        var k = uri.ToString();
        if (_keys.TryGetValue(k, out var cached))
        {
            return cached;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", PlutoClient.UserAgent);
        using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var key = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
        if (key.Length != 16)
        {
            throw new CryptographicException($"encryption key is {key.Length} bytes, expected 16");
        }

        if (_keys.Count > 64)
        {
            _keys.Clear();
        }

        _keys[k] = key;
        return key;
    }

    private static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        for (var i = 0; i < 8; i++)
        {
            iv[15 - i] = (byte)(sequence >> (8 * i));
        }

        return iv;
    }

    private static byte[] Decrypt(byte[] data, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var length = data.Length - (data.Length % 16);
        try
        {
            return aes.DecryptCbc(data.AsSpan(0, length), iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException)
        {
            return aes.DecryptCbc(data.AsSpan(0, length), iv, PaddingMode.None);
        }
    }

    public sealed class Playlist
    {
        public string Url { get; set; } = string.Empty;

        public string Text { get; set; } = string.Empty;

        public List<Segment> Segments { get; } = new();

        public double TargetDuration { get; set; } = 6;

        public bool Ended { get; set; }
    }

    public sealed class Segment
    {
        public long Sequence { get; init; }

        public Uri Uri { get; init; } = null!;

        public string Method { get; init; } = "NONE";

        public Uri? KeyUri { get; init; }

        public byte[]? Iv { get; init; }

        /// <summary>True when the playlist marks this segment as the start of a new piece (#EXT-X-DISCONTINUITY).</summary>
        public bool Discontinuity { get; init; }

        /// <summary>Which piece (programme, ad...) the segment belongs to: the discontinuity sequence number.</summary>
        public long Piece { get; init; }

        /// <summary>Wall-clock start from #EXT-X-PROGRAM-DATE-TIME, when the playlist gives it.</summary>
        public DateTimeOffset? Start { get; init; }

        public double Duration { get; init; }
    }
}
