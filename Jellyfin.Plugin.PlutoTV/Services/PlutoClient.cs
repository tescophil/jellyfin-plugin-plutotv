using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.PlutoTV.Configuration;
using Jellyfin.Plugin.PlutoTV.Models;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Talks to Pluto TV: opens a session (JWT) via boot.pluto.tv, lists channels with their guide,
/// and builds stitcher stream URLs. Replaces what pluto_tv_scraper did.
/// </summary>
public class PlutoClient
{
    /// <summary>User-Agent to send; configurable in the plugin settings.</summary>
    public static string UserAgent => Pick(Plugin.Instance?.Configuration.UserAgent, PlutoDefaults.UserAgent);

    /// <summary>Removes the session token from any message before it is stored or shown.</summary>
    public static string Sanitize(string message) =>
        Regex.Replace(message, "jwt=[^&\\s\"']+", "jwt=...");

    private static PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    private static string Pick(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string AddQuery(string url, string query) => url + (url.Contains('?') ? "&" : "?") + query;

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30);

    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<PlutoClient> _logger;
    private readonly ConcurrentDictionary<string, PlutoSession> _sessions = new();
    private readonly SemaphoreSlim _sessionLock = new(1, 1);

    public PlutoClient(IHttpClientFactory httpFactory, ILogger<PlutoClient> logger)
    {
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public async Task<PlutoSession> GetSessionAsync(RegionSpec region, string clientId, bool force, CancellationToken ct)
    {
        if (!force && _sessions.TryGetValue(region.Code, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
        {
            return cached;
        }

        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && _sessions.TryGetValue(region.Code, out cached) && cached.Expires > DateTimeOffset.UtcNow)
            {
                return cached;
            }

            var session = await BootAsync(region, clientId, ct).ConfigureAwait(false);
            _sessions[region.Code] = session;
            return session;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    /// <summary>Opens a brand-new session without touching the cached one (used by the health checks).</summary>
    public Task<PlutoSession> OpenSessionAsync(RegionSpec region, string clientId, CancellationToken ct) =>
        BootAsync(region, clientId, ct);

    private async Task<PlutoSession> BootAsync(RegionSpec region, string clientId, CancellationToken ct)
    {
        var pairs = new List<(string Key, string Value)>();
        foreach (var line in Pick(Cfg.BootParameters, PlutoDefaults.BootParameters)
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var i = line.IndexOf('=', StringComparison.Ordinal);
            if (i > 0)
            {
                pairs.Add((line[..i].Trim(), line[(i + 1)..].Trim()));
            }
        }

        if (!pairs.Any(p => p.Key.Equals("clientID", StringComparison.OrdinalIgnoreCase)))
        {
            pairs.Add(("clientID", clientId));
        }

        var url = AddQuery(
            Pick(Cfg.BootUrl, PlutoDefaults.BootUrl),
            string.Join("&", pairs.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))));

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (!string.IsNullOrWhiteSpace(region.Ip))
        {
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", region.Ip);
        }

        var http = _httpFactory.CreateClient(NamedClient.Default);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var token = Str(root, "sessionToken");
        var stitcher = Nested(root, "servers", "stitcher");
        var stitcherParams = Str(root, "stitcherParams") ?? string.Empty;

        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(stitcher))
        {
            throw new InvalidOperationException("Pluto boot response had no sessionToken / stitcher server.");
        }

        _logger.LogDebug("Opened Pluto session for region {Region}", region.Code);
        return new PlutoSession
        {
            Token = token,
            Stitcher = stitcher,
            StitcherParams = stitcherParams,
            Country = Nested(root, "session", "countryCode") ?? Nested(root, "session", "activeRegion"),
            Expires = DateTimeOffset.UtcNow + SessionLifetime
        };
    }

    /// <summary>Builds a playable master playlist URL for a channel using the session's own stitcher host.</summary>
    public string BuildStreamUrl(PlutoSession session, string plutoChannelId)
    {
        var host = session.Stitcher.TrimEnd('/');
        foreach (var suffix in new[] { "/v1", "/v2" })
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                host = host[..^suffix.Length];
            }
        }

        var query = session.StitcherParams.TrimStart('?', '&');
        void Ensure(string key, string value)
        {
            if (!query.Contains(key + "=", StringComparison.Ordinal))
            {
                query += (query.Length > 0 ? "&" : string.Empty) + key + "=" + value;
            }
        }

        Ensure("jwt", Uri.EscapeDataString(session.Token));
        Ensure("masterJWTPassthrough", "true");
        Ensure("includeExtendedEvents", "true");

        var template = Pick(Cfg.StreamTemplate, PlutoDefaults.StreamTemplate);
        if (!template.Contains("{host}", StringComparison.Ordinal) || !template.Contains("{id}", StringComparison.Ordinal))
        {
            template = PlutoDefaults.StreamTemplate;
        }

        return template
            .Replace("{host}", host, StringComparison.Ordinal)
            .Replace("{id}", Uri.EscapeDataString(plutoChannelId), StringComparison.Ordinal)
            .Replace("{query}", query, StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns the highest-bandwidth variant (media playlist) of a master playlist, so a player follows exactly one
    /// playlist. Falls back to the master URL when it has no variants, uses separate audio renditions, or cannot
    /// be read.
    /// </summary>
    public async Task<string> ResolveBestVariantAsync(string masterUrl, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, masterUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            var http = _httpFactory.CreateClient(NamedClient.Default);
            using var resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var variant = PickBestVariant(text, resp.RequestMessage?.RequestUri ?? new Uri(masterUrl));
            return variant ?? masterUrl;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            _logger.LogDebug(ex, "Could not read the Pluto master playlist; using it as it is");
            return masterUrl;
        }
    }

    /// <summary>The highest-bandwidth variant URL, or null to keep the master (see <see cref="ResolveBestVariantAsync"/>).</summary>
    public static string? PickBestVariant(string master, Uri baseUri)
    {
        var lines = master.Split('\n').Select(l => l.Trim()).ToList();
        if (lines.Any(l => l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)
                           && l.Contains("TYPE=AUDIO", StringComparison.Ordinal)
                           && l.Contains("URI=", StringComparison.Ordinal)))
        {
            return null;
        }

        string? best = null;
        var bestBandwidth = -1L;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                continue;
            }

            var m = System.Text.RegularExpressions.Regex.Match(lines[i], @"(?<![A-Z-])BANDWIDTH=(\d+)");
            var bw = m.Success && long.TryParse(m.Groups[1].Value, out var parsed) ? parsed : 0;
            var uri = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && l[0] != '#');
            if (uri != null && bw > bestBandwidth)
            {
                best = new Uri(baseUri, uri).ToString();
                bestBandwidth = bw;
            }
        }

        return best;
    }

    /// <summary>
    /// Pluto answers each guide request with only about 12 hours of programmes, whatever window is asked for, but a
    /// request that starts later returns the next 12 hours. So the guide is fetched in 12-hour pieces up to the
    /// hours set in the settings, and the pieces are joined per channel.
    /// </summary>
    private static readonly TimeSpan GuideChunk = TimeSpan.FromHours(12);

    private const int FetchAttempts = 3;

    /// <summary>How long to wait for Pluto to answer, or to send more, before trying again.</summary>
    internal static TimeSpan AnswerTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <param name="wantsGuide">
    /// Whether a channel is turned on. Programmes are only kept for those, and a region with none turned on gets its
    /// channel list from one request instead of the whole guide.
    /// </param>
    public async Task<List<PlutoChannel>> FetchChannelsAsync(
        RegionSpec region, PlutoSession session, int guideHours, Func<PlutoChannel, bool> wantsGuide, CancellationToken ct)
    {
        var from = DateTime.UtcNow;
        var to = from.AddHours(Math.Clamp(guideHours, 1, 72));
        var chunkEnd = from + GuideChunk < to ? from + GuideChunk : to;

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        List<PlutoChannel> channels = new();
        try
        {
            channels = await ReadLegacyChannelsAsync(
                GuideUrl(from, chunkEnd),
                session,
                region,
                null,
                ch =>
                {
                    var want = wantsGuide(ch);
                    if (want)
                    {
                        wanted.Add(ch.PlutoId);
                    }

                    return want;
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger.LogWarning(ex, "Primary Pluto channel list failed for {Region}; trying fallback", region.Code);
            channels = new List<PlutoChannel>();
            wanted.Clear();
        }

        if (channels.Count == 0)
        {
            var json = await GetJsonAsync(
                Pick(Cfg.GuideChannelsUrl, PlutoDefaults.GuideChannelsUrl), session, region, ct).ConfigureAwait(false);
            channels = ParseGuideChannels(json, region);
            _logger.LogInformation("Pluto region {Region}: {Count} channels", region.Code, channels.Count);
            Activity.Add(ActivityKind.Refresh, $"Region {region.Code}: {channels.Count} channels (no guide data)");
            return channels;
        }

        if (wanted.Count == 0)
        {
            _logger.LogInformation("Pluto region {Region}: {Count} channels, none turned on, so no guide kept (1 request)", region.Code, channels.Count);
            Activity.Add(ActivityKind.Refresh, $"Region {region.Code}: {channels.Count} channels, none turned on (no guide downloaded)");
            return channels;
        }

        // Later pieces of the guide, only for the channels that are turned on. A piece that fails just leaves the guide shorter.
        var byId = channels.Where(c => wanted.Contains(c.PlutoId)).ToDictionary(c => c.PlutoId);
        var pieces = 1;
        for (var start = chunkEnd; start < to; start += GuideChunk)
        {
            var end = start + GuideChunk < to ? start + GuideChunk : to;
            try
            {
                var more = await ReadLegacyChannelsAsync(GuideUrl(start, end), session, region, wanted, _ => true, ct).ConfigureAwait(false);
                foreach (var extra in more)
                {
                    if (!byId.TryGetValue(extra.PlutoId, out var ch))
                    {
                        continue;
                    }

                    var have = ch.Programmes.Select(p => p.Start).ToHashSet();
                    ch.Programmes.AddRange(extra.Programmes.Where(p => have.Add(p.Start)));
                }

                pieces++;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TimeoutException)
            {
                _logger.LogWarning(ex, "Pluto guide for {Region} from {Start:u} failed; guide will be shorter", region.Code, start);
                Activity.Add(ActivityKind.Warning, $"Region {region.Code}: guide from {start:HH:mm} UTC could not be fetched ({ex.Message})");
                break;
            }
        }

        var lastEnd = byId.Values.SelectMany(c => c.Programmes).Select(p => p.Stop).DefaultIfEmpty().Max();
        var hours = lastEnd == default ? 0 : Math.Max(0, (int)Math.Round((lastEnd.UtcDateTime - from).TotalHours));
        _logger.LogInformation(
            "Pluto region {Region}: {Count} channels, guide for {Hours} hours kept for {Wanted} turned on ({Pieces} requests)",
            region.Code, channels.Count, hours, wanted.Count, pieces);
        Activity.Add(ActivityKind.Refresh, $"Region {region.Code}: {channels.Count} channels, guide for {hours} hours for the {wanted.Count} turned on");
        return channels;
    }

    private string GuideUrl(DateTime start, DateTime stop)
    {
        const string Fmt = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        return AddQuery(
            Pick(Cfg.ChannelsUrl, PlutoDefaults.ChannelsUrl),
            $"start={start.ToString(Fmt, CultureInfo.InvariantCulture)}&stop={stop.ToString(Fmt, CultureInfo.InvariantCulture)}");
    }

    private static readonly System.Text.RegularExpressions.Regex MetaCategory = new(
        @"^(all|all channels|featured|favou?rites?|recent(ly)?( added| watched)?|new|new on pluto.*|popular|trending|most popular|top.*|pluto tv picks|continue watching|my channels|channel guide|local now)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Pluto's own category lists (Movies, Kids, Sports...). Returns channelId -> category name, or null when the
    /// endpoint did not answer in a shape we understand. Best effort only.
    /// </summary>
    public async Task<(Dictionary<string, string>? Map, string Note)> FetchCategoriesAsync(
        RegionSpec region, PlutoSession session, CancellationToken ct)
    {
        var baseUrl = Pick(Cfg.CategoriesUrl, PlutoDefaults.CategoriesUrl);
        var urls = baseUrl.Contains('?') ? new[] { baseUrl } : new[] { baseUrl + "?offset=0&limit=1000", baseUrl };

        var note = "no answer";
        foreach (var url in urls)
        {
            try
            {
                var json = await GetJsonAsync(url, session, region, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                JsonElement list = root;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("data", out var d)) { list = d; }
                    else if (root.TryGetProperty("categories", out var c)) { list = c; }
                }

                if (list.ValueKind != JsonValueKind.Array)
                {
                    note = "unexpected response shape";
                    continue;
                }

                var map = new Dictionary<string, string>();
                var names = 0;
                foreach (var cat in list.EnumerateArray())
                {
                    var name = Str(cat, "name");
                    if (string.IsNullOrWhiteSpace(name) || MetaCategory.IsMatch(name.Trim()))
                    {
                        continue;
                    }

                    names++;
                    foreach (var prop in new[] { "channelIDs", "channelIds", "channels" })
                    {
                        if (!cat.TryGetProperty(prop, out var ids) || ids.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var idEl in ids.EnumerateArray())
                        {
                            var id = idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : Str(idEl, "id") ?? Str(idEl, "_id");
                            if (!string.IsNullOrEmpty(id))
                            {
                                map.TryAdd(id, name.Trim());
                            }
                        }

                        break;
                    }
                }

                if (map.Count > 0)
                {
                    return (map, $"{names} categories covering {map.Count} channels");
                }

                note = $"{names} categories but no channel ids";
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                note = ex.Message;
            }
        }

        return (null, note);
    }

    private static HttpRequestMessage BuildRequest(string url, PlutoSession session, RegionSpec region)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + session.Token);
        if (!string.IsNullOrWhiteSpace(region.Ip))
        {
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", region.Ip);
        }

        return req;
    }

    private async Task<string> GetJsonAsync(string url, PlutoSession session, RegionSpec region, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(AnswerTimeout);
        try
        {
            using var req = BuildRequest(url, session, region);
            var http = _httpFactory.CreateClient(NamedClient.Default);
            using var resp = await http.SendAsync(req, wait.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"Pluto didn't answer within {AnswerTimeout.TotalSeconds:0} seconds", ex);
        }
    }

    /// <summary>
    /// Reads api.pluto.tv/v2/channels (an array of channels, each with an embedded "timelines" guide) one channel at
    /// a time as it downloads, so the whole response is never held in memory at once (it runs to tens of MB for the
    /// bigger regions). Programmes are only built for channels where <paramref name="keepProgrammes"/> says so.
    /// </summary>
    /// <param name="onlyIds">If set, channels whose Pluto id is not in it are skipped entirely.</param>
    private async Task<List<PlutoChannel>> ReadLegacyChannelsAsync(
        string url,
        PlutoSession session,
        RegionSpec region,
        IReadOnlySet<string>? onlyIds,
        Func<PlutoChannel, bool> keepProgrammes,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            // Limits each wait for Pluto, not the whole download: it starts again with every channel that arrives.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(AnswerTimeout);
            string problem;
            try
            {
                return await ReadLegacyChannelsOnceAsync(url, session, region, onlyIds, keepProgrammes, wait).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                problem = $"Pluto didn't answer within {AnswerTimeout.TotalSeconds:0} seconds";
            }
            catch (IOException ex) when (!ct.IsCancellationRequested)
            {
                problem = "the connection to Pluto was lost";
                _logger.LogDebug(ex, "Pluto channel download for {Region} broke off", region.Code);
            }

            // Not an HttpRequestException: those fall back to a list without a guide, which would throw away the saved one.
            if (attempt >= FetchAttempts)
            {
                throw new TimeoutException($"{problem} ({FetchAttempts} tries)");
            }

            _logger.LogWarning("Pluto channel list for {Region}: {Problem}; trying again", region.Code, problem);
            Activity.Add(ActivityKind.Warning, $"Region {region.Code}: {problem}; trying again");
            await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
        }
    }

    private async Task<List<PlutoChannel>> ReadLegacyChannelsOnceAsync(
        string url,
        PlutoSession session,
        RegionSpec region,
        IReadOnlySet<string>? onlyIds,
        Func<PlutoChannel, bool> keepProgrammes,
        CancellationTokenSource wait)
    {
        var ct = wait.Token;
        using var req = BuildRequest(url, session, region);
        var http = _httpFactory.CreateClient(NamedClient.Default);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        var result = new List<PlutoChannel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var c in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, cancellationToken: ct).ConfigureAwait(false))
        {
            wait.CancelAfter(AnswerTimeout);
            if (c.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = Str(c, "_id") ?? Str(c, "id");
            if (string.IsNullOrEmpty(id) || !seen.Add(id) || (onlyIds != null && !onlyIds.Contains(id)))
            {
                continue;
            }

            if (c.TryGetProperty("isStitched", out var stitched) && stitched.ValueKind == JsonValueKind.False)
            {
                continue;
            }

            var group = Str(c, "category") ?? "Pluto TV";
            var ch = new PlutoChannel
            {
                PlutoId = id,
                Region = region.Code,
                Key = id + "-" + region.Code,
                Name = Str(c, "name") ?? id,
                Number = IntOf(c, "number") ?? 0,
                Group = group,
                Summary = Str(c, "summary"),
                Logo = Nested(c, "colorLogoPNG", "path") ?? Nested(c, "solidLogoPNG", "path")
                       ?? Nested(c, "featuredImage", "path")
            };

            if (keepProgrammes(ch) && c.TryGetProperty("timelines", out var timelines) && timelines.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in timelines.EnumerateArray())
                {
                    var p = ParseTimeline(t, group);
                    if (p != null)
                    {
                        ch.Programmes.Add(p);
                    }
                }
            }

            result.Add(ch);
        }

        return result;
    }

    private static PlutoProgramme? ParseTimeline(JsonElement t, string fallbackCategory)
    {
        if (!DateTimeOffset.TryParse(Str(t, "start"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
            || !DateTimeOffset.TryParse(Str(t, "stop"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stop))
        {
            return null;
        }

        t.TryGetProperty("episode", out var ep);
        var title = Str(t, "title") ?? Nested(ep, "series", "name") ?? Str(ep, "name") ?? "Untitled";
        var epName = Str(ep, "name");
        return new PlutoProgramme
        {
            Start = start,
            Stop = stop,
            Title = title,
            SubTitle = !string.IsNullOrEmpty(epName) && epName != title ? epName : null,
            Description = Str(ep, "description") ?? Str(ep, "summary"),
            Season = IntOf(ep, "season"),
            Episode = IntOf(ep, "number"),
            Icon = Nested(ep, "poster", "path") ?? Nested(ep, "thumbnail", "path"),
            Category = Str(ep, "genre") ?? fallbackCategory,
            SubGenre = Str(ep, "subGenre"),
            SeriesType = Nested(ep, "series", "type")
        };
    }

    // Shape of service-channels.clusters.pluto.tv/v2/guide/channels (fallback; no guide data).
    private static List<PlutoChannel> ParseGuideChannels(string json, RegionSpec region)
    {
        var result = new List<PlutoChannel>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) ? d : root;
        if (data.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        var seen = new HashSet<string>();
        foreach (var c in data.EnumerateArray())
        {
            var id = Str(c, "id") ?? Str(c, "_id");
            if (string.IsNullOrEmpty(id) || !seen.Add(id))
            {
                continue;
            }

            string? logo = null;
            if (c.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
            {
                foreach (var img in images.EnumerateArray())
                {
                    var type = Str(img, "type");
                    if (type != null && type.Contains("logo", StringComparison.OrdinalIgnoreCase))
                    {
                        logo = Str(img, "url");
                        break;
                    }
                }
            }

            result.Add(new PlutoChannel
            {
                PlutoId = id,
                Region = region.Code,
                Key = id + "-" + region.Code,
                Name = Str(c, "name") ?? id,
                Number = IntOf(c, "number") ?? 0,
                Group = Str(c, "category") ?? "Pluto TV",
                Summary = Str(c, "summary"),
                Logo = logo
            });
        }

        return result;
    }

    private static string? Str(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.ToString(),
            _ => null
        };
    }

    private static int? IntOf(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
        {
            return null;
        }

        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
        {
            return n;
        }

        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s) ? s : null;
    }

    private static string? Nested(JsonElement e, params string[] path)
    {
        var cur = e;
        for (var i = 0; i < path.Length - 1; i++)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(path[i], out var next))
            {
                return null;
            }

            cur = next;
        }

        return Str(cur, path[^1]);
    }
}
