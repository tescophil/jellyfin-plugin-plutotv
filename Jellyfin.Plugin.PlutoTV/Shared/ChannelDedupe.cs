// ChannelDedupe.cs - shared duplicate-channel check for tescophil's Jellyfin Live TV plugins (BBC, Pluto TV, Plex TV).
//
// Self-contained: it needs only the BCL, Jellyfin.Controller and Microsoft.Extensions.Logging, so the same file can be
// copied unchanged into each plugin. Each plugin compiles its own copy into its own assembly, so the identical type
// names never clash.
//
// How it works
// - Every plugin has a priority list (default "BBC", "Pluto", "Plex", highest first). A plugin's own place in it is
//   found from its name.
// - The other copies of a channel are read from the channels Jellyfin's Live TV already has from the other tuners
//   (any tuner type: M3U, HDHomeRun...). The plugin never changes those tuners or their channels.
// - A plugin only leaves a channel out of its own playlist and guide when a HIGHER-priority source has a WORKING copy
//   of it. Lower-priority sources never make a plugin skip anything, so the plugins can't skip each other's copies.
// - "Working" comes from the other plugin's own stream checks when it publishes them (see Publish: a small JSON file
//   per plugin in Jellyfin's data folder, under livetv-dedupe/). For a source that publishes nothing (an older plugin
//   version, an aerial tuner, a plain M3U), the copy's stream is probed directly: its HLS playlist or MPEG-TS stream
//   has to deliver real media.
// - Channels match by cleaned-up name (case, punctuation and suffixes such as HD/UK ignored; "loose" matching also
//   ignores filler words such as "TV" and "Channel") or by guide id (tvg-id / call sign).
// - Always-keep and always-skip lists override the check for single channels.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Shared.LiveTvDedupe;

/// <summary>The duplicate-check settings of one plugin.</summary>
public sealed class DedupeSettings
{
    /// <summary>The built-in priority list, highest first.</summary>
    public const string DefaultPriority = "BBC\nPluto\nPlex";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Sources, highest priority first, one per line. Each line is matched (ignoring case) against a tuner's name and
    /// address in Jellyfin's Live TV settings. A line "*" stands for every tuner not named on another line; without
    /// one, unlisted tuners count as higher priority than everything listed (their channels are kept, never ours).
    /// </summary>
    public string Priority { get; set; } = DefaultPriority;

    /// <summary>
    /// On: skip only when the higher-priority copy works (its plugin's own checks, or a probe of its stream).
    /// Off: skip whenever a higher-priority source has the channel at all.
    /// </summary>
    public bool RequireWorkingCopy { get; set; } = true;

    /// <summary>Loose matching: also ignore filler words ("TV", "Channel", "The"...) and allow one name to be the start of the other.</summary>
    public bool LooseMatching { get; set; }

    /// <summary>Channel names (or keys) never skipped, one per line.</summary>
    public string AlwaysKeep { get; set; } = string.Empty;

    /// <summary>Channel names (or keys) always skipped, one per line.</summary>
    public string AlwaysSkip { get; set; } = string.Empty;
}

/// <summary>One of this plugin's channels, as the duplicate check sees it.</summary>
public sealed class DedupeChannel
{
    /// <summary>The plugin's own stable key for the channel.</summary>
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Guide ids: tvg-id, call sign, slug... Any one matching another copy's guide id is a match.</summary>
    public List<string> GuideIds { get; set; } = new();

    /// <summary>Result of the plugin's own stream check: true works, false fails, null not checked.</summary>
    public bool? Working { get; set; }

    /// <summary>Whether the plugin currently sends the channel to Jellyfin (for the published file only).</summary>
    public bool Published { get; set; } = true;
}

/// <summary>A channel left out, and why.</summary>
public sealed class DedupeSkip
{
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>"name", "guide id", "always-skip list".</summary>
    public string MatchedBy { get; set; } = string.Empty;

    public string? OtherName { get; set; }

    public string? OtherSource { get; set; }

    /// <summary>How the other copy was found to work: "its plugin's check", "stream probe", "not checked".</summary>
    public string? OtherCheckedBy { get; set; }

    /// <summary>One plain sentence for the settings page.</summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>A channel that matched a higher-priority copy but was kept, because that copy did not work.</summary>
public sealed class DedupeKept
{
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;
}

public sealed class DedupeResult
{
    public List<DedupeSkip> Skipped { get; set; } = new();

    public List<DedupeKept> Kept { get; set; } = new();

    /// <summary>Other sources seen, with their rank relative to this plugin: "BBC iPlayer (higher, 54 channels)".</summary>
    public List<string> Sources { get; set; } = new();

    /// <summary>Problems worth showing (a tuner's channels could not be read...).</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>The duplicate check. One instance per plugin; thread-safe.</summary>
public sealed class ChannelDedupe
{
    private const string BoardFolder = "livetv-dedupe";
    private static readonly TimeSpan BoardFreshFor = TimeSpan.FromDays(3);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _selfName;
    private readonly IConfigurationManager _config;
    private readonly IApplicationPaths _paths;
    private readonly IServiceProvider _services;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger _logger;

    /// <param name="selfName">This plugin's name as it appears in the priority list, e.g. "Plex".</param>
    public ChannelDedupe(
        string selfName,
        IConfigurationManager config,
        IApplicationPaths paths,
        IServiceProvider services,
        IHttpClientFactory httpFactory,
        ILogger logger)
    {
        _selfName = selfName;
        _config = config;
        _paths = paths;
        _services = services;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    // ------------------------------------------------------------------ published check results

    private sealed class Board
    {
        public string Source { get; set; } = string.Empty;

        public string? TunerId { get; set; }

        public DateTimeOffset Updated { get; set; }

        public List<DedupeChannel> Channels { get; set; } = new();
    }

    private string BoardDir => Path.Combine(_paths.DataPath, BoardFolder);

    private static string FileNameOf(string source) =>
        Regex.Replace(source.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-') + ".json";

    /// <summary>
    /// Publishes this plugin's channels and their check results for the other plugins' duplicate checks. Call it after
    /// each run of the plugin's stream checks.
    /// </summary>
    public void Publish(IEnumerable<DedupeChannel> channels, string? ownTunerId)
    {
        try
        {
            Directory.CreateDirectory(BoardDir);
            var board = new Board { Source = _selfName, TunerId = ownTunerId, Updated = DateTimeOffset.UtcNow, Channels = channels.ToList() };
            var path = Path.Combine(BoardDir, FileNameOf(_selfName));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(board, Json));
            File.Move(tmp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not publish channel check results for the duplicate check");
        }
    }

    private List<Board> ReadBoards()
    {
        var list = new List<Board>();
        try
        {
            if (!Directory.Exists(BoardDir))
            {
                return list;
            }

            foreach (var file in Directory.EnumerateFiles(BoardDir, "*.json"))
            {
                try
                {
                    var board = JsonSerializer.Deserialize<Board>(File.ReadAllText(file));
                    if (board != null && !string.Equals(board.Source, _selfName, StringComparison.OrdinalIgnoreCase)
                        && DateTimeOffset.UtcNow - board.Updated < BoardFreshFor)
                    {
                        list.Add(board);
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Unreadable duplicate-check file {File}", file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not list duplicate-check files");
        }

        return list;
    }

    // ------------------------------------------------------------------ priority

    private static List<string> PriorityLines(string? text) =>
        (string.IsNullOrWhiteSpace(text) ? DedupeSettings.DefaultPriority : text)
        .Split(new[] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();

    /// <summary>Position in the priority list (0 = highest); unlisted names take the "*" line, or -1 (above all) without one.</summary>
    internal static int Rank(List<string> lines, string description)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i] != "*" && description.Contains(lines[i], StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        var star = lines.IndexOf("*");
        return star >= 0 ? star : -1;
    }

    // ------------------------------------------------------------------ the check

    private sealed class Copy
    {
        public string Source { get; init; } = string.Empty;

        public string? TunerId { get; init; }

        public int Rank { get; init; }

        public string Name { get; init; } = string.Empty;

        public List<string> GuideIds { get; init; } = new();

        public string? StreamUrl { get; init; }

        public bool? Working { get; set; }
    }

    /// <summary>
    /// Works out which of <paramref name="mine"/> to leave out. Reads the channels Jellyfin's Live TV has from every
    /// tuner except <paramref name="ownTunerId"/>; changes nothing anywhere.
    /// </summary>
    public async Task<DedupeResult> FindSkipsAsync(
        IReadOnlyList<DedupeChannel> mine, DedupeSettings settings, string? ownTunerId, CancellationToken ct)
    {
        var result = new DedupeResult();
        var lines = PriorityLines(settings.Priority);
        var selfRank = Rank(lines, _selfName);
        var keep = NameList(settings.AlwaysKeep, settings.LooseMatching);
        var skip = NameList(settings.AlwaysSkip, settings.LooseMatching);

        var copies = await ReadOtherCopiesAsync(lines, ownTunerId, result, ct).ConfigureAwait(false);
        foreach (var g in copies.GroupBy(c => c.Source))
        {
            var rank = g.First().Rank;
            var where = rank < selfRank ? "higher priority" : rank == selfRank ? "same priority" : "lower priority";
            result.Sources.Add($"{g.Key} ({where}, {g.Count()} channels)");
        }

        // Only higher-priority sources can make this plugin skip a channel.
        var higher = copies.Where(c => c.Rank < selfRank).ToList();
        var byName = higher.GroupBy(c => Clean(c.Name, settings.LooseMatching)).Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.ToList());
        var byGuide = higher.SelectMany(c => c.GuideIds.Select(id => (Id: CleanId(id), Copy: c)))
            .Where(x => x.Id.Length >= 3)
            .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Select(x => x.Copy).Distinct().ToList());
        var probes = new ConcurrentDictionary<string, Task<bool>>(StringComparer.Ordinal);

        foreach (var ch in mine)
        {
            ct.ThrowIfCancellationRequested();
            var clean = Clean(ch.Name, settings.LooseMatching);
            if (keep.Contains(clean) || keep.Contains(ch.Key.ToLowerInvariant()))
            {
                continue;
            }

            if (skip.Contains(clean) || skip.Contains(ch.Key.ToLowerInvariant()))
            {
                result.Skipped.Add(new DedupeSkip
                {
                    Key = ch.Key, Name = ch.Name, MatchedBy = "always-skip list", Reason = "On the always-skip list."
                });
                continue;
            }

            var matches = new List<(Copy Copy, string By)>();
            foreach (var c in byName.TryGetValue(clean, out var named) ? named : new List<Copy>())
            {
                matches.Add((c, "name"));
            }

            if (settings.LooseMatching && clean.Contains(' ', StringComparison.Ordinal))
            {
                // Loose: one name may be the start of the other ("Dave" vs "Dave ja vu" is not, "Crime 360" vs "Crime 360 Plus" is).
                foreach (var (name, list) in byName)
                {
                    if (name != clean && name.Contains(' ', StringComparison.Ordinal)
                        && (name.StartsWith(clean + " ", StringComparison.Ordinal) || clean.StartsWith(name + " ", StringComparison.Ordinal)))
                    {
                        matches.AddRange(list.Select(c => (c, "similar name")));
                    }
                }
            }

            foreach (var id in ch.GuideIds.Select(CleanId).Where(id => id.Length >= 3).Distinct())
            {
                if (byGuide.TryGetValue(id, out var list))
                {
                    matches.AddRange(list.Where(c => !matches.Any(m => ReferenceEquals(m.Copy, c))).Select(c => (c, "guide id")));
                }
            }

            if (matches.Count == 0)
            {
                continue;
            }

            DedupeSkip? decision = null;
            var broken = new List<string>();
            foreach (var (copy, by) in matches.OrderBy(m => m.Copy.Rank).ThenBy(m => m.By == "name" ? 0 : 1))
            {
                string checkedBy;
                bool works;
                if (!settings.RequireWorkingCopy)
                {
                    works = true;
                    checkedBy = "not checked";
                }
                else if (copy.Working is bool known)
                {
                    works = known;
                    checkedBy = "its plugin's check";
                }
                else if (!string.IsNullOrEmpty(copy.StreamUrl))
                {
                    works = await probes.GetOrAdd(copy.StreamUrl, u => ProbeAsync(u, ct)).ConfigureAwait(false);
                    checkedBy = "stream probe";
                }
                else
                {
                    works = false;
                    checkedBy = "no stream address to check";
                }

                if (works)
                {
                    decision = new DedupeSkip
                    {
                        Key = ch.Key,
                        Name = ch.Name,
                        MatchedBy = by,
                        OtherName = copy.Name,
                        OtherSource = copy.Source,
                        OtherCheckedBy = checkedBy,
                        Reason = $"\"{copy.Name}\" on {copy.Source} (matched by {by}"
                                 + (settings.RequireWorkingCopy ? $"; works, by {checkedBy})" : ")")
                    };
                    break;
                }

                broken.Add($"\"{copy.Name}\" on {copy.Source}");
            }

            if (decision != null)
            {
                result.Skipped.Add(decision);
            }
            else if (broken.Count > 0)
            {
                result.Kept.Add(new DedupeKept
                {
                    Key = ch.Key,
                    Name = ch.Name,
                    Reason = "Kept: " + string.Join(", ", broken) + (broken.Count == 1 ? " doesn't" : " don't") + " work right now."
                });
            }
        }

        return result;
    }

    /// <summary>Every channel of every other tuner in Jellyfin's Live TV, with its source name, rank and published check result.</summary>
    private async Task<List<Copy>> ReadOtherCopiesAsync(List<string> lines, string? ownTunerId, DedupeResult result, CancellationToken ct)
    {
        var options = _config.GetConfiguration<LiveTvOptions>("livetv");
        var tuners = (options.TunerHosts ?? Array.Empty<TunerHostInfo>())
            .Where(t => !string.Equals(t.Id, ownTunerId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(t => t.Id ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        var copies = new List<Copy>();
        if (tuners.Count == 0)
        {
            return copies;
        }

        var hosts = _services.GetService(typeof(IEnumerable<ITunerHost>)) as IEnumerable<ITunerHost> ?? Array.Empty<ITunerHost>();
        var channels = new List<ChannelInfo>();
        foreach (var host in hosts)
        {
            if (!tuners.Values.Any(t => string.Equals(t.Type, host.Type, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                // The cached lists Jellyfin made at its last guide refresh, so other plugins' playlists aren't re-read.
                channels.AddRange(await host.GetChannels(true, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read the {Type} tuners' channels for the duplicate check", host.Type);
                result.Notes.Add($"Could not read the {host.Name} channels: {ex.Message}");
            }
        }

        var boards = ReadBoards();
        foreach (var ci in channels)
        {
            if (string.IsNullOrEmpty(ci.TunerHostId) || !tuners.TryGetValue(ci.TunerHostId, out var tuner))
            {
                continue;
            }

            var source = string.IsNullOrWhiteSpace(tuner.FriendlyName) ? tuner.Type + " tuner" : tuner.FriendlyName;
            var ids = new List<string>();
            if (!string.IsNullOrWhiteSpace(ci.TunerChannelId))
            {
                ids.Add(ci.TunerChannelId);
            }

            if (!string.IsNullOrWhiteSpace(ci.CallSign))
            {
                ids.Add(ci.CallSign);
            }

            var copy = new Copy
            {
                Source = source,
                TunerId = tuner.Id,
                Rank = Rank(lines, source + " " + tuner.Url),
                Name = ci.Name ?? string.Empty,
                GuideIds = ids,
                StreamUrl = ci.Path
            };

            // That plugin's own verdict, when it publishes one for this tuner.
            var board = boards.FirstOrDefault(b => string.Equals(b.TunerId, tuner.Id, StringComparison.OrdinalIgnoreCase))
                        ?? boards.FirstOrDefault(b => b.TunerId == null && (source + " " + tuner.Url).Contains(b.Source, StringComparison.OrdinalIgnoreCase));
            if (board != null)
            {
                var name = Clean(copy.Name, false);
                var entry = board.Channels.FirstOrDefault(c => Clean(c.Name, false) == name)
                            ?? board.Channels.FirstOrDefault(c => c.GuideIds.Select(CleanId).Intersect(ids.Select(CleanId)).Any(i => i.Length >= 3));
                copy.Working = entry?.Working;
            }

            copies.Add(copy);
        }

        return copies;
    }

    // ------------------------------------------------------------------ matching

    private static readonly string[] Suffixes = { "hd", "fhd", "uhd", "sd", "4k", "uk", "gb", "us", "usa", "england", "intl", "international" };

    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "the", "tv", "channel", "channels", "network", "television", "on", "by", "presents", "live", "plus"
    };

    /// <summary>
    /// A channel name cleaned for comparing: lower case, accents and punctuation removed, "&amp;" read as "and",
    /// bracketed parts and trailing HD/UK-style suffixes dropped. Loose also drops filler words anywhere.
    /// </summary>
    public static string Clean(string? name, bool loose)
    {
        var s = (name ?? string.Empty).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        s = sb.ToString().ToLowerInvariant().Replace("&", " and ", StringComparison.Ordinal).Replace("+", " plus ", StringComparison.Ordinal);
        s = Regex.Replace(s, @"\([^)]*\)|\[[^\]]*\]", " ");
        var words = Regex.Split(s, "[^a-z0-9]+").Where(w => w.Length > 0).ToList();
        while (words.Count > 1 && Suffixes.Contains(words[^1]))
        {
            words.RemoveAt(words.Count - 1);
        }

        if (loose)
        {
            var kept = words.Where(w => !Filler.Contains(w) && w != "and").ToList();
            if (kept.Count > 0)
            {
                words = kept;
            }
        }

        return string.Join(' ', words);
    }

    /// <summary>A guide id cleaned for comparing: lower case, letters and digits only, a trailing ".uk"-style country part dropped.</summary>
    public static string CleanId(string? id)
    {
        var s = (id ?? string.Empty).Trim().ToLowerInvariant();
        var at = s.IndexOf('@', StringComparison.Ordinal);
        if (at > 0)
        {
            s = s[..at];
        }

        s = Regex.Replace(s, @"\.(uk|gb|us|ca|de|fr|es|it|au)$", string.Empty);
        return Regex.Replace(s, "[^a-z0-9]", string.Empty);
    }

    private static HashSet<string> NameList(string? text, bool loose)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(Clean(line, loose));
            set.Add(line.ToLowerInvariant());
        }

        set.Remove(string.Empty);
        return set;
    }

    // ------------------------------------------------------------------ stream probe

    /// <summary>
    /// Whether a stream address delivers media: an HLS playlist whose newest segment is MPEG-TS or fMP4 (AES-128
    /// segments are decrypted first), or a direct MPEG-TS stream. Reads at most a few hundred KB.
    /// </summary>
    public async Task<bool> ProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var http = _httpFactory.CreateClient();
            var (first, firstUri) = await ReadAsync(http, new Uri(url), 512 * 1024, null, cts.Token).ConfigureAwait(false);
            if (first == null)
            {
                return false;
            }

            if (!LooksLikePlaylist(first))
            {
                return IsMedia(first, first.Length);
            }

            var text = Encoding.UTF8.GetString(first);
            var playlistUri = firstUri;
            if (text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                var variant = LowestVariant(text);
                if (variant == null)
                {
                    return false;
                }

                playlistUri = new Uri(firstUri, variant);
                var (media, mediaUri) = await ReadAsync(http, playlistUri, 512 * 1024, null, cts.Token).ConfigureAwait(false);
                if (media == null)
                {
                    return false;
                }

                text = Encoding.UTF8.GetString(media);
                playlistUri = mediaUri;
            }

            var lines = text.Split('\n').Select(l => l.Trim()).ToList();
            var segments = lines.Where(l => l.Length > 0 && l[0] != '#').ToList();
            if (segments.Count == 0)
            {
                return false;
            }

            byte[]? key = null, iv = null;
            var keyLine = lines.LastOrDefault(l => l.StartsWith("#EXT-X-KEY", StringComparison.Ordinal));
            if (keyLine != null && keyLine.Contains("METHOD=AES-128", StringComparison.Ordinal))
            {
                var m = Regex.Match(keyLine, "URI=\"([^\"]+)\"");
                if (!m.Success)
                {
                    return false;
                }

                var (k, _) = await ReadAsync(http, new Uri(playlistUri, m.Groups[1].Value), 64, null, cts.Token).ConfigureAwait(false);
                if (k == null || k.Length != 16)
                {
                    return false;
                }

                key = k;
                var ivm = Regex.Match(keyLine, "IV=0x([0-9A-Fa-f]+)");
                if (ivm.Success)
                {
                    iv = Convert.FromHexString(ivm.Groups[1].Value.PadLeft(32, '0')[^32..]);
                }
                else
                {
                    var seqLine = lines.FirstOrDefault(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal));
                    long.TryParse(seqLine?["#EXT-X-MEDIA-SEQUENCE:".Length..], out var seq);
                    seq += segments.Count - 1;
                    iv = new byte[16];
                    for (var i = 0; i < 8; i++)
                    {
                        iv[15 - i] = (byte)((seq >> (8 * i)) & 0xFF);
                    }
                }
            }
            else if (keyLine != null && !keyLine.Contains("METHOD=NONE", StringComparison.Ordinal))
            {
                // DRM or another method this probe can't read: a segment that downloads counts.
                var (seg, _) = await ReadAsync(http, new Uri(playlistUri, segments[^1]), 65536, 65535, cts.Token).ConfigureAwait(false);
                return seg is { Length: >= 1024 };
            }

            var (data, _) = await ReadAsync(http, new Uri(playlistUri, segments[^1]), 65536, 65535, cts.Token).ConfigureAwait(false);
            if (data == null)
            {
                return false;
            }

            if (key != null)
            {
                var len = data.Length - (data.Length % 16);
                if (len < 32)
                {
                    return false;
                }

                using var aes = Aes.Create();
                aes.Key = key;
                data = aes.DecryptCbc(data.AsSpan(0, len), iv!, PaddingMode.None);
            }

            return IsMedia(data, data.Length);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UriFormatException or OperationCanceledException
                                       or CryptographicException or FormatException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            _logger.LogDebug(ex, "Duplicate check: probing {Url} failed", Redact(url));
            return false;
        }
    }

    private static async Task<(byte[]? Data, Uri FinalUri)> ReadAsync(HttpClient http, Uri uri, int max, long? rangeEnd, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36");
        if (rangeEnd != null)
        {
            req.Headers.Range = new RangeHeaderValue(0, rangeEnd);
        }

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var final = resp.RequestMessage?.RequestUri ?? uri;
        if (!resp.IsSuccessStatusCode)
        {
            return (null, final);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[max];
        var total = 0;
        while (total < max)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return (buffer.AsSpan(0, total).ToArray(), final);
    }

    private static bool LooksLikePlaylist(byte[] data)
    {
        var start = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
        return data.Length >= start + 7 && Encoding.ASCII.GetString(data, start, 7) == "#EXTM3U";
    }

    private static string? LowestVariant(string master)
    {
        var lines = master.Split('\n').Select(l => l.Trim()).ToList();
        string? best = null;
        var bestBw = long.MaxValue;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                continue;
            }

            var m = Regex.Match(lines[i], @"(?<![A-Z-])BANDWIDTH=(\d+)");
            var bw = m.Success && long.TryParse(m.Groups[1].Value, out var b) ? b : long.MaxValue - 1;
            var uri = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && l[0] != '#');
            if (uri != null && (best == null || bw < bestBw))
            {
                best = uri;
                bestBw = bw;
            }
        }

        return best;
    }

    /// <summary>MPEG-TS (sync bytes 188 apart) or fMP4/MP4 boxes.</summary>
    private static bool IsMedia(byte[] b, int length)
    {
        for (var start = 0; start < Math.Min(188, length); start++)
        {
            var ok = true;
            for (var n = 0; n < 5; n++)
            {
                var p = start + (n * 188);
                if (p >= length || b[p] != 0x47)
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                return true;
            }
        }

        if (length >= 8)
        {
            var box = Encoding.ASCII.GetString(b, 4, 4);
            return box is "ftyp" or "styp" or "moof" or "moov" or "sidx" or "emsg";
        }

        return false;
    }

    private static string Redact(string url) => Regex.Replace(url, "(?i)(key|token|jwt|x-plex-token)=[^&]+", "$1=...");
}
