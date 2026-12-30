using System.Collections.Concurrent;
using System.Text;
using Jellyfin.Plugin.PlutoTV.Configuration;
using Jellyfin.Plugin.PlutoTV.Models;
using Jellyfin.Plugin.Shared.LiveTvDedupe;
using Jellyfin.Plugin.Shared.Subtitles;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Orchestrates a refresh: fetch channels + guide for every region, health-check the streams, then work out which
/// channels a higher-priority tuner in Jellyfin already has (the shared duplicate check).
/// </summary>
public class PlutoService
{
    /// <summary>This plugin's name in the duplicate-check priority list.</summary>
    public const string DedupeName = "Pluto";

    private readonly PlutoClient _client;
    private readonly ChannelStore _store;
    private readonly SubtitleStore _subtitles;
    private readonly HealthChecker _checker;
    private readonly StreamRemuxer _remuxer;
    private readonly FirstOpen _firstOpen;
    private readonly ChannelDedupe _dedupe;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<PlutoService> _logger;
    private readonly SemaphoreSlim _run = new(1, 1);
    private int _rechecking;
    private int _detailsSaved;
    private ConcurrentQueue<string> _detailsFailed = new();

    public PlutoService(
        PlutoClient client,
        ChannelStore store,
        HealthChecker checker,
        StreamRemuxer remuxer,
        FirstOpen firstOpen,
        SubtitleStore subtitles,
        IServerConfigurationManager config,
        IApplicationPaths paths,
        IServiceProvider services,
        IHttpClientFactory httpFactory,
        ILogger<PlutoService> logger)
    {
        _client = client;
        _store = store;
        _checker = checker;
        _remuxer = remuxer;
        _firstOpen = firstOpen;
        _subtitles = subtitles;
        _logger = logger;
        _httpFactory = httpFactory;
        _dedupe = new ChannelDedupe(DedupeName, config, paths, services, httpFactory, logger);
    }

    public bool IsRunning => _run.CurrentCount == 0;

    /// <summary>0-100 while a refresh runs.</summary>
    public double Progress { get; private set; }

    /// <summary>Short description of the current step.</summary>
    public string Phase { get; private set; } = string.Empty;

    private sealed class Tee : IProgress<double>
    {
        private readonly PlutoService _owner;
        private readonly IProgress<double>? _inner;

        public Tee(PlutoService owner, IProgress<double>? inner)
        {
            _owner = owner;
            _inner = inner;
        }

        public void Report(double value)
        {
            _owner.Progress = value;
            _inner?.Report(value);
        }
    }

    public void StartBackgroundRefresh()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAsync(true, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background Pluto refresh failed");
            }
        });
    }

    /// <summary>First-use helper so the playlist is never empty just because no scheduled run has happened yet.</summary>
    public async Task EnsureChannelsAsync(CancellationToken ct)
    {
        if (_store.GetChannels().Count == 0)
        {
            await RefreshAsync(false, null, ct).ConfigureAwait(false);
        }
    }

    public async Task RefreshAsync(bool runHealthChecks, IProgress<double>? progress, CancellationToken ct)
    {
        if (!await _run.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("Pluto refresh already running; skipping");
            return;
        }

        try
        {
            Activity.Add(ActivityKind.Refresh, runHealthChecks ? "Refresh started: fetching channels and checking streams" : "Refresh started: fetching channels");
            progress = new Tee(this, progress);
            progress.Report(0);
            Phase = "Fetching channels and guide";
            var cfg = Plugin.Instance!.Configuration;
            var run = new RunSummary { Started = DateTimeOffset.UtcNow };
            var regions = ChannelStore.AllRegions(cfg);
            var fetched = new List<PlutoChannel>();
            var okRegions = new HashSet<string>();

            // Programmes are only downloaded and kept for channels that are turned on (same rules as the Channels table).
            var selections = _store.GetSelections();
            var isIncluded = ChannelStore.InclusionTest(cfg, selections);

            var own = ChannelStore.ParseRegions(cfg.Regions).Select(r => r.Code).ToHashSet(StringComparer.Ordinal);
            var countries = new HashSet<string>(StringComparer.Ordinal);
            var regionIndex = 0;
            foreach (var region in regions)
            {
                Phase = $"Fetching channels ({region.Code})";
                progress.Report(10.0 * regionIndex++ / regions.Count);

                // "local" is this server's own country, which is one of the known regions too: don't fetch the same list again.
                // Unless some of its channels were turned on by hand, as those have keys of their own.
                if (!own.Contains(region.Code) && countries.Contains(ChannelStore.CountryOf(region.Code))
                    && !selections.Any(s => s.Value && s.Key.EndsWith("-" + region.Code, StringComparison.Ordinal)))
                {
                    okRegions.Add(region.Code);
                    continue;
                }

                try
                {
                    var session = await _client.GetSessionAsync(region, cfg.ClientId, true, ct).ConfigureAwait(false);

                    // Categories first: a channel's category can decide whether it is turned on (excluded groups).
                    Dictionary<string, string>? map = null;
                    if (cfg.UsePlutoCategories)
                    {
                        string note;
                        (map, note) = await _client.FetchCategoriesAsync(region, session, ct).ConfigureAwait(false);
                        var catLine = $"{region.Code}: {(map == null ? "category list not available (" + note + "), using each channel's own category" : note)}";
                        run.CategoryNote = run.CategoryNote == null ? catLine : run.CategoryNote + "\n" + catLine;
                        Activity.Add(map == null ? ActivityKind.Warning : ActivityKind.Refresh, "Categories " + catLine);
                    }

                    bool WantsGuide(PlutoChannel ch)
                    {
                        if (map != null && map.TryGetValue(ch.PlutoId, out var cat))
                        {
                            ch.Group = cat;
                        }

                        return isIncluded(ch);
                    }

                    var regionChannels = await _client.FetchChannelsAsync(region, session, cfg.GuideHours, WantsGuide, ct).ConfigureAwait(false);
                    if (map != null)
                    {
                        foreach (var ch in regionChannels)
                        {
                            if (map.TryGetValue(ch.PlutoId, out var cat))
                            {
                                ch.Group = cat;
                            }
                        }
                    }

                    fetched.AddRange(regionChannels);
                    okRegions.Add(region.Code);
                    if (own.Contains(region.Code) && regionChannels.Count > 0 && !string.IsNullOrEmpty(session.Country))
                    {
                        countries.Add(ChannelStore.CountryOf(session.Country));
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not fetch Pluto channels for region {Region}", region.Code);
                    Activity.Add(ActivityKind.Error, $"Could not fetch channels for region {region.Code}: {ex.Message}");
                    var failLine = $"Region '{region.Code}' failed: {ex.Message}";
                    run.Note = run.Note == null ? failLine : run.Note + "; " + failLine;
                }
            }

            // Keep the previous list for any region that failed so a blip does not empty the lineup.
            var configured = regions.Select(r => r.Code).ToHashSet();
            fetched.AddRange(_store.GetChannels().Where(c => configured.Contains(c.Region) && !okRegions.Contains(c.Region)));

            if (fetched.Count == 0)
            {
                run.Finished = DateTimeOffset.UtcNow;
                run.Note ??= "No channels returned by Pluto.";
                _store.SetRun(run);
                return;
            }

            _store.ReplaceChannels(fetched, cfg);
            run.Channels = fetched.Count;
            progress?.Report(10);

            var included = _store.GetViews(cfg).Where(v => v.Included).Select(v => v.Channel).ToList();

            // Saved once and reused: programmes show their channel's logo when programme pictures are off.
            Phase = "Saving channel logos";
            try
            {
                var http = _httpFactory.CreateClient(MediaBrowser.Common.Net.NamedClient.Default);
                await ChannelLogos.SyncAsync(fetched, http, _logger, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save channel logos");
            }

            if (runHealthChecks && cfg.HealthChecksEnabled && included.Count > 0)
            {
                Phase = "Checking streams";
                await RunHealthChecksAsync(included, regions, run, progress, ct).ConfigureAwait(false);
            }

            Phase = "Looking for channels other tuners already have";
            progress?.Report(92);
            await RunDuplicateCheckAsync(included, cfg, run, false, ct).ConfigureAwait(false);

            run.Finished = DateTimeOffset.UtcNow;
            _store.SetRun(run);
            Phase = string.Empty;
            progress?.Report(100);
            _logger.LogInformation(
                "Pluto refresh done: {Channels} channels, {Checked} checked, {Failed} failing",
                run.Channels, run.Checked, run.Failed);
            foreach (var (problem, count) in run.TopErrors ?? new Dictionary<string, int>())
            {
                Activity.Add(ActivityKind.Warning, $"Most common problem: {problem} ({count} channel{(count == 1 ? string.Empty : "s")})");
            }

            Activity.Add(ActivityKind.Refresh, $"Refresh finished: {run.Channels} channels, {run.Checked} checked, {run.Failed} failing, {_store.GetSkipped().Count} left out as duplicates");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Pluto refresh cancelled before it finished");
            Activity.Add(ActivityKind.Warning, "Refresh cancelled before it finished");
            throw;
        }
        catch (Exception ex)
        {
            // Never stop without a word: say so in the plugin's log and on the Channels tab.
            var step = string.IsNullOrEmpty(Phase) ? string.Empty : $" while {char.ToLowerInvariant(Phase[0])}{Phase[1..]}";
            _logger.LogError(ex, "Pluto refresh stopped{Step}", step);
            Activity.Add(ActivityKind.Error, $"Refresh stopped{step}: {ex.Message}");
            var last = _store.GetRunInfo().LastRun ?? new RunSummary();
            last.Note = $"The last refresh stopped at {DateTime.Now:HH:mm}{step}: {ex.Message}";
            _store.SetRun(last);
            throw;
        }
        finally
        {
            Phase = string.Empty;
            _run.Release();
        }
    }

    /// <summary>
    /// Runs only the duplicate check, for Jellyfin's request for the channel list, so changes in the other plugins since
    /// the last refresh count. When it takes longer than a moment it carries on in the background and Jellyfin gets the
    /// last result. Does nothing during a refresh, which ends with a check of its own.
    /// </summary>
    public async Task RecheckDuplicatesAsync(CancellationToken ct)
    {
        // Reading the other tuners' channels can make Jellyfin ask for this plugin's list again; that nested request
        // must not wait for this check.
        if (IsRunning || Interlocked.CompareExchange(ref _rechecking, 1, 0) != 0)
        {
            return;
        }

        var check = Task.Run(async () =>
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                var cfg = Plugin.Instance!.Configuration;
                var included = _store.GetViews(cfg).Where(v => v.Included).Select(v => v.Channel).ToList();
                var run = _store.GetRunInfo().LastRun;
                if (run == null || included.Count == 0)
                {
                    return;
                }

                await RunDuplicateCheckAsync(included, cfg, run, true, limit.Token).ConfigureAwait(false);
                if (!IsRunning)
                {
                    _store.SetRun(run);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Duplicate check failed; keeping the previous result");
            }
            finally
            {
                Interlocked.Exchange(ref _rechecking, 0);
            }
        });
        try
        {
            await check.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Activity.Add(ActivityKind.Info, "The duplicate check is taking a while, so Jellyfin got the channel list from the last check");
        }
    }

    /// <summary>Tells the other plugins about changed duplicate settings, so they needn't wait for the next refresh.</summary>
    public void ShareDuplicateSettings(PluginConfiguration cfg) => _dedupe.PublishSettings(DedupeSettingsOf(cfg));

    /// <summary>The duplicate-check settings, from the plugin configuration.</summary>
    public static DedupeSettings DedupeSettingsOf(PluginConfiguration cfg) => new()
    {
        Enabled = cfg.DuplicateCheck,
        Priority = cfg.DuplicatePriority,
        RequireWorkingCopy = cfg.DuplicateRequireWorking,
        LooseMatching = string.Equals(cfg.DuplicateMatching, "Loose", StringComparison.OrdinalIgnoreCase),
        CompareSchedules = cfg.DuplicateCompareSchedules,
        OwnCopies = true,
        AlwaysKeep = cfg.DuplicateAlwaysKeep,
        AlwaysSkip = cfg.DuplicateAlwaysSkip
    };

    /// <summary>
    /// Publishes our check results for the other plugins, then works out which of our channels a higher-priority
    /// tuner already has working. Other tuners and their channels are only read, never changed.
    /// </summary>
    private async Task RunDuplicateCheckAsync(List<PlutoChannel> included, PluginConfiguration cfg, RunSummary run, bool recheck, CancellationToken ct)
    {
        var health = _store.GetHealth();
        var ours = included.Select(c => new DedupeChannel
        {
            Key = c.Key,
            Name = c.Name,
            GuideIds = new List<string> { c.Key, c.PlutoId }.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList(),
            Working = health.TryGetValue(c.Key, out var h) && h.LastChecked != null ? h.Healthy : null,
            Published = !ChannelStore.IsHidden(cfg, health, c.Key)
        }).ToList();

        var settings = DedupeSettingsOf(cfg);
        if (!settings.Enabled)
        {
            _store.SetSkipped(Array.Empty<SkippedChannel>());
            _dedupe.Publish(ours, cfg.RegisteredTunerId, settings);
            return;
        }

        try
        {
            var byKey = included.ToDictionary(c => c.Key, StringComparer.Ordinal);
            Task<IReadOnlyList<DedupeProgramme>> ScheduleOf(DedupeChannel ch, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<DedupeProgramme>>(byKey[ch.Key].Programmes.Select(p => new DedupeProgramme
                {
                    Start = p.Start, Stop = p.Stop, Title = p.Title, SubTitle = p.SubTitle, Season = p.Season, Episode = p.Episode
                }).ToList());
            var result = await _dedupe.FindSkipsAsync(ours, settings, cfg.RegisteredTunerId, ScheduleOf, ct).ConfigureAwait(false);
            var skipped = result.Skipped.Select(s => new SkippedChannel
            {
                Key = s.Key,
                Name = s.Name,
                MatchedBy = s.MatchedBy,
                OtherName = s.OtherName,
                OtherSource = s.OtherSource,
                Reason = s.Reason
            }).ToList();
            var before = _store.GetSkipped().Keys.ToHashSet(StringComparer.Ordinal);
            _store.SetSkipped(skipped);
            ChannelDedupe.Mark(ours, result.Skipped);
            _dedupe.Publish(ours, cfg.RegisteredTunerId, settings);
            run.DuplicateNotes = result.Sources.Count + result.Notes.Count == 0
                ? new List<string> { "No other tuners in Live TV" }
                : result.Sources.Concat(result.Notes).ToList();
            run.DuplicatesKept = result.Kept.Select(k => k.Name + ": " + k.Reason).ToList();
            if (recheck && before.SetEquals(skipped.Select(s => s.Key)))
            {
                return;
            }

            Activity.Add(ActivityKind.Refresh, $"Duplicate check: {skipped.Count} channels left out; other sources: {string.Join("; ", run.DuplicateNotes)}");
            foreach (var s in skipped.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
            {
                Activity.Add(ActivityKind.Info, "Left out as a duplicate: " + s.Reason, s.Name);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Keep the previous verdicts rather than suddenly adding every duplicate back.
            _logger.LogWarning(ex, "Duplicate check failed; keeping the previous result");
            Activity.Add(ActivityKind.Warning, "Duplicate check failed, previous result kept: " + ex.Message);
            run.DuplicateNotes = new List<string> { "Check failed: " + ex.Message };
        }
    }

    /// <summary>A scan for one channel's check. It looks for words in a WebVTT track unless some were seen lately.</summary>
    private SubtitleScan NewScan(string key) => new() { ReadText = _subtitles.NeedsText(key, DateTime.UtcNow) };

    private async Task RunHealthChecksAsync(
        List<PlutoChannel> channels, List<RegionSpec> regions, RunSummary run, IProgress<double>? progress, CancellationToken ct)
    {
        var cfg = Plugin.Instance!.Configuration;
        var regionMap = regions.ToDictionary(r => r.Code);
        var results = new ConcurrentDictionary<string, (bool Ok, string? Error)>();
        var subtitles = new ConcurrentDictionary<string, SubtitleScan>();
        var samples = new ConcurrentDictionary<string, ConcurrentBag<string>>();
        using var gate = new SemaphoreSlim(Math.Clamp(cfg.CheckConcurrency, 1, 16));
        var done = 0;
        var total = channels.Count;
        (_detailsSaved, _detailsFailed) = (0, new ConcurrentQueue<string>());

        await Task.WhenAll(channels.Select(async channel =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!regionMap.TryGetValue(channel.Region, out var region))
                {
                    return;
                }

                var trace = new StringBuilder();
                var (ok, error) = await CheckWithRetryAsync(channel, region, cfg, trace, subtitles.GetOrAdd(channel.Key, k => NewScan(k)), ct).ConfigureAwait(false);
                var clean = error == null ? null : PlutoClient.Sanitize(error);
                results[channel.Key] = (ok, clean);
                if (!ok && clean != null)
                {
                    var bag = samples.GetOrAdd(clean, _ => new ConcurrentBag<string>());
                    if (bag.Count < 2)
                    {
                        bag.Add($"### {channel.Name} ({channel.Key}) -> {clean}\n{trace}");
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Health check skipped for {Channel}", channel.Name);
            }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                progress?.Report(10 + (80.0 * n / total));
            }
        })).ConfigureAwait(false);

        if (_detailsSaved > 0 || !_detailsFailed.IsEmpty)
        {
            Activity.Add(ActivityKind.Refresh, $"Saved the details of {_detailsSaved} channel{(_detailsSaved == 1 ? string.Empty : "s")} for Jellyfin, so opening them the first time is fast"
                + (_detailsFailed.IsEmpty ? string.Empty : $"; {_detailsFailed.Count} didn't work and will be tried at the next check: {string.Join(", ", _detailsFailed.Order(StringComparer.OrdinalIgnoreCase).Take(20))}"));
        }

        // Which channels have subtitles, from the same playlists and segments and a look into the WebVTT tracks.
        _subtitles.Update(subtitles, DateTime.UtcNow);
        Activity.Add(ActivityKind.Refresh, _subtitles.Summary(channels.Select(c => c.Key)));
        foreach (var example in channels.Where(c => subtitles.TryGetValue(c.Key, out var s) && s.Example != null)
                     .Select(c => (c.Name, Scan: subtitles[c.Key])).DistinctBy(e => string.Join(",", e.Scan.Tracks.Select(t => t.Format).Distinct())).Take(4))
        {
            Activity.Add(ActivityKind.Info, "Subtitle track as listed: " + example.Scan.Example, example.Name);
        }

        foreach (var (channel, message) in SubtitleScan.TextReport(channels.Where(c => subtitles.ContainsKey(c.Key)).Select(c => (c.Name, subtitles[c.Key]))))
        {
            Activity.Add(channel == null ? ActivityKind.Refresh : ActivityKind.Info, message, channel);
        }

        run.Checked = results.Count;
        run.TopErrors = results.Values
            .Where(v => !v.Ok && v.Error != null)
            .GroupBy(v => v.Error!)
            .OrderByDescending(g => g.Count())
            .Take(5)
            .ToDictionary(g => g.Key, g => g.Count());
        run.Samples = samples
            .OrderByDescending(kv => results.Values.Count(v => v.Error == kv.Key))
            .Take(5)
            .SelectMany(kv => kv.Value)
            .ToList();

        // Empty playlists / 404s are real verdicts about a channel (Pluto lists many channels that are not
        // available on this connection). What would point at US instead is network errors, timeouts or
        // 401/403/429 on most channels, or ffmpeg refusing nearly every channel that otherwise looks fine.
        var all = results.ToDictionary(k => k.Key, v => v.Value);
        var systemic = all.Values.Count(v => !v.Ok && v.Error != null && IsSystemic(v.Error));
        var deepFailed = all.Values.Count(v => !v.Ok && v.Error != null && v.Error.StartsWith("no decodable video", StringComparison.Ordinal));
        var reachedDeep = deepFailed + all.Values.Count(v => v.Ok);

        var unreliable = all.Count >= 10 && systemic > all.Count * 0.5;
        if (!unreliable && cfg.DeepCheckWithFfmpeg && deepFailed >= 10 && deepFailed > reachedDeep * 0.8)
        {
            foreach (var key in all.Where(kv => !kv.Value.Ok && kv.Value.Error != null
                                                && kv.Value.Error.StartsWith("no decodable video", StringComparison.Ordinal))
                         .Select(kv => kv.Key).ToList())
            {
                all[key] = (true, null);
            }

            run.Note = $"ffmpeg could not decode {deepFailed} of {reachedDeep} channels whose streams otherwise look fine, so the ffmpeg result was ignored this run.";
            _logger.LogWarning("{Note}", run.Note);
        }

        run.Failed = all.Count(r => !r.Value.Ok);
        _store.ApplyHealth(all, !unreliable);
        run.HealthResultsApplied = !unreliable;

        if (unreliable)
        {
            run.Failed = results.Count(r => !r.Value.Ok);
            run.Note = $"{systemic} of {all.Count} checks hit network/authorisation errors - looks like a connection or session problem, so channels were NOT hidden.";
            _logger.LogWarning(
                "{Note} Most common problems: {Errors}",
                run.Note,
                string.Join("; ", run.TopErrors.Select(e => $"{e.Key} x{e.Value}")));
        }

        // Every failing channel, with its reason, in the activity log.
        var names = channels.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First().Name);
        foreach (var (key, result) in all.Where(kv => !kv.Value.Ok)
                     .OrderBy(kv => names.GetValueOrDefault(kv.Key, kv.Key), StringComparer.OrdinalIgnoreCase))
        {
            Activity.Add(ActivityKind.Warning, "Stream check failed: " + (result.Error ?? "unknown problem"), names.GetValueOrDefault(key, key));
        }

        if (!string.IsNullOrEmpty(run.Note))
        {
            Activity.Add(ActivityKind.Warning, run.Note);
        }
    }

    /// <summary>
    /// Each check uses its own fresh Pluto session, and "empty playlist"-type answers get one more try:
    /// Pluto sometimes answers a channel with an empty playlist and serves it normally a minute later.
    /// </summary>
    private async Task<(bool Ok, string? Error)> CheckWithRetryAsync(
        PlutoChannel channel, RegionSpec region, PluginConfiguration cfg, StringBuilder trace, SubtitleScan subtitles, CancellationToken ct)
    {
        try
        {
            var session = await _client.OpenSessionAsync(region, cfg.ClientId, ct).ConfigureAwait(false);
            var result = await _checker.CheckAsync(_client.BuildStreamUrl(session, channel.PlutoId), cfg.TreatEndlistAsFailure, cfg.DeepCheckWithFfmpeg, ct, trace, subtitles).ConfigureAwait(false);
            if (!result.Ok && result.Error != null && IsRetryable(result.Error))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                trace.AppendLine("--- first attempt: " + result.Error + " -> retrying with a fresh session ---");
                session = await _client.OpenSessionAsync(region, cfg.ClientId, ct).ConfigureAwait(false);
                result = await _checker.CheckAsync(_client.BuildStreamUrl(session, channel.PlutoId), cfg.TreatEndlistAsFailure, cfg.DeepCheckWithFfmpeg, ct, trace, subtitles).ConfigureAwait(false);
            }

            if (result.Ok && cfg.SaveDetailsAhead)
            {
                await SaveDetailsAsync(channel, region, cfg, ct).ConfigureAwait(false);
            }

            return result;
        }
        catch (HttpRequestException ex)
        {
            return (false, "network error: " + ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return (false, "session error: " + ex.Message);
        }
    }

    /// <summary>
    /// Saves what Jellyfin needs to know before it plays a channel that has just passed its check. Somebody watching comes
    /// first: then it is left to the next check.
    /// </summary>
    private async Task SaveDetailsAsync(PlutoChannel channel, RegionSpec region, PluginConfiguration cfg, CancellationToken ct)
    {
        if (ActiveStreams.Any)
        {
            return;
        }

        try
        {
            var configured = cfg.ServerBaseUrl?.Trim().TrimEnd('/');
            var opening = _firstOpen.BeginAhead(
                LiveTvRegistrar.PlaylistPath,
                server => PlaylistBuilder.StreamUrl(string.IsNullOrEmpty(configured) ? server : configured, cfg, channel),
                channel.Name);
            if (!await opening.WantedAsync().ConfigureAwait(false))
            {
                return;
            }

            // A session of its own, as for any stream: Pluto plays one channel per session.
            var session = await _client.OpenSessionAsync(region, Guid.NewGuid().ToString(), ct).ConfigureAwait(false);
            var url = _client.BuildStreamUrl(session, channel.PlutoId);
            if (await _remuxer.SaveDetailsAsync(url, channel.Name, opening, ct).ConfigureAwait(false) is not { } saved)
            {
                return;
            }

            if (saved)
            {
                Interlocked.Increment(ref _detailsSaved);
            }
            else
            {
                _detailsFailed.Enqueue(channel.Name);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // It says nothing about whether the channel works.
            _detailsFailed.Enqueue(channel.Name);
            _logger.LogDebug(ex, "Could not save the details of {Channel} ahead", channel.Name);
        }
    }

    private static bool IsRetryable(string error) =>
        error.StartsWith("playlist has no segments", StringComparison.Ordinal)
        || error == "timed out"
        || error.StartsWith("network error", StringComparison.Ordinal)
        || error.StartsWith("HTTP 5", StringComparison.Ordinal);

    private static bool IsSystemic(string error) =>
        error.StartsWith("network error", StringComparison.Ordinal)
        || error.StartsWith("session error", StringComparison.Ordinal)
        || error == "timed out"
        || error.StartsWith("HTTP 401", StringComparison.Ordinal)
        || error.StartsWith("HTTP 403", StringComparison.Ordinal)
        || error.StartsWith("HTTP 429", StringComparison.Ordinal);
}
