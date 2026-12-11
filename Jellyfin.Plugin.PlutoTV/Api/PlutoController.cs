using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.PlutoTV.Configuration;
using Jellyfin.Plugin.PlutoTV.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Api;

/// <summary>
/// Playlist / guide / stream endpoints (protected by the plugin's access key, because Jellyfin's Live TV
/// fetches them without credentials) plus admin endpoints used by the settings page.
/// </summary>
[ApiController]
[Route("PlutoTV")]
public class PlutoController : ControllerBase
{
    private readonly PlutoService _service;
    private readonly PlutoClient _client;
    private readonly ChannelStore _store;
    private readonly PlaylistBuilder _builder;
    private readonly StreamRemuxer _remuxer;
    private readonly ITaskManager _taskManager;
    private readonly ISessionManager _sessions;
    private readonly ILiveTvManager _liveTv;
    private readonly LiveTvRegistrar _registrar;
    private readonly Microsoft.Extensions.Hosting.IHostApplicationLifetime _lifetime;
    private readonly ILogger<PlutoController> _logger;

    public PlutoController(
        PlutoService service,
        PlutoClient client,
        ChannelStore store,
        PlaylistBuilder builder,
        StreamRemuxer remuxer,
        ITaskManager taskManager,
        ISessionManager sessions,
        ILiveTvManager liveTv,
        LiveTvRegistrar registrar,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime,
        ILogger<PlutoController> logger)
    {
        _service = service;
        _client = client;
        _store = store;
        _builder = builder;
        _remuxer = remuxer;
        _taskManager = taskManager;
        _sessions = sessions;
        _liveTv = liveTv;
        _registrar = registrar;
        _lifetime = lifetime;
        _logger = logger;
    }

    private static PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    private bool KeyOk(string? key)
    {
        var expected = Encoding.UTF8.GetBytes(Cfg.AccessKey ?? string.Empty);
        var actual = Encoding.UTF8.GetBytes(key ?? string.Empty);
        return expected.Length > 0 && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private string BaseUrl()
    {
        var configured = Cfg.ServerBaseUrl?.Trim().TrimEnd('/');
        return !string.IsNullOrEmpty(configured)
            ? configured
            : $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
    }

    [HttpGet("playlist.m3u")]
    [AllowAnonymous]
    public async Task<IActionResult> Playlist([FromQuery] string? key, [FromQuery] string? region, CancellationToken ct)
    {
        if (!KeyOk(key))
        {
            return Unauthorized();
        }

        await _service.EnsureChannelsAsync(ct).ConfigureAwait(false);
        return Content(_builder.BuildM3u(BaseUrl(), Cfg, region), "audio/x-mpegurl", Encoding.UTF8);
    }

    [HttpGet("guide.xml")]
    [AllowAnonymous]
    public async Task<IActionResult> Guide([FromQuery] string? key, [FromQuery] string? region, CancellationToken ct)
    {
        if (!KeyOk(key))
        {
            return Unauthorized();
        }

        await _service.EnsureChannelsAsync(ct).ConfigureAwait(false);
        return Content(_builder.BuildXmltv(BaseUrl(), Cfg, region), "application/xml", Encoding.UTF8);
    }

    /// <summary>Generated logo (initials on a coloured background) for channels Pluto gives no logo for.</summary>
    [HttpGet("icon/{key}.png")]
    [AllowAnonymous]
    public IActionResult Icon(string key)
    {
        var channel = _store.GetChannels().FirstOrDefault(c => c.Key == key);
        if (channel == null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(IconGenerator.GetPng(channel.Name), "image/png");
    }

    /// <summary>
    /// Playlist entries point here. We open (or reuse) a fresh Pluto session and redirect to the real stitcher
    /// URL, so the 24h/1h JWT expiry problem of static M3U files never happens.
    /// </summary>
    [HttpGet("stream/{region}/{channelId}.m3u8")]
    [AllowAnonymous]
    public async Task<IActionResult> Stream(string region, string channelId, [FromQuery] string? key, CancellationToken ct)
    {
        if (!KeyOk(key))
        {
            return Unauthorized();
        }

        var spec = ChannelStore.AllRegions(Cfg)
            .FirstOrDefault(r => string.Equals(r.Code, region, StringComparison.OrdinalIgnoreCase));
        if (spec == null)
        {
            return NotFound();
        }

        try
        {
            // Every stream gets a Pluto session of its own: Pluto plays one channel per session, so two streams on
            // one session knock each other off.
            var session = await _client.OpenSessionAsync(spec, Guid.NewGuid().ToString(), ct).ConfigureAwait(false);
            Response.Headers.CacheControl = "no-store";
            return Redirect(_client.BuildStreamUrl(session, channelId));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not open Pluto session for stream request");
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Playlist entries point here when "repackage streams" is on: the Pluto stream, remuxed by ffmpeg into one
    /// continuous MPEG-TS feed with smooth timestamps (see <see cref="StreamRemuxer"/>).
    /// </summary>
    [HttpGet("live/{region}/{channelId}.ts")]
    [AllowAnonymous]
    public async Task Live(string region, string channelId, [FromQuery] string? key)
    {
        var ct = HttpContext.RequestAborted;
        if (!KeyOk(key))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var spec = ChannelStore.AllRegions(Cfg)
            .FirstOrDefault(r => string.Equals(r.Code, region, StringComparison.OrdinalIgnoreCase));
        if (spec == null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!_remuxer.Available)
        {
            _logger.LogWarning("Jellyfin's ffmpeg was not found; sending the Pluto stream without repackaging");
            Response.Redirect($"{BaseUrl()}/PlutoTV/stream/{Uri.EscapeDataString(region)}/{Uri.EscapeDataString(channelId)}.m3u8?key={Uri.EscapeDataString(key!)}");
            return;
        }

        // Open the first session before answering, so a Pluto outage gives Jellyfin a clean error.
        // Every stream gets a Pluto session (and client id) of its own, kept for its restarts. Pluto plays one channel
        // per session: with one shared session, starting a second stream stalled the first, its restart opened a new
        // shared session, and that in turn knocked the second one off.
        var streamClientId = Guid.NewGuid().ToString();
        string firstUrl;
        try
        {
            var session = await _client.OpenSessionAsync(spec, streamClientId, ct).ConfigureAwait(false);
            firstUrl = _client.BuildStreamUrl(session, channelId);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not open Pluto session for stream request");
            Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        // Hand the feeder the master playlist: it follows the best quality level itself and keeps the others, where
        // it looks for the sound of ads that arrive without any on the best level.
        async Task<string> GetUrl(bool fresh, CancellationToken token)
        {
            if (!fresh)
            {
                return firstUrl;
            }

            var session = await _client.OpenSessionAsync(spec, streamClientId, token).ConfigureAwait(false);
            return _client.BuildStreamUrl(session, channelId);
        }

        var name = _store.GetChannels().FirstOrDefault(c => c.PlutoId == channelId && c.Region == spec.Code)?.Name ?? channelId;
        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "video/mp2t";
        Response.Headers.CacheControl = "no-store";
        await Response.StartAsync(ct).ConfigureAwait(false);

        // Jellyfin sometimes keeps a Live TV stream open after everyone has stopped watching it, and with a video mode
        // that re-encodes, that costs a lot of CPU for nothing. Stop the stream ourselves then.
        // Also stop when Jellyfin shuts down: a live stream never ends by itself, and an open request would hold up
        // the shutdown until systemd gives up and kills the server.
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.ApplicationStopping);
        using var running = ActiveStreams.Start(name, spec.Code, channelId);
        var guard = StopWhenUnwatchedAsync(name, streamCts, running);
        try
        {
            await _remuxer.CopyToAsync(GetUrl, PlutoClient.UserAgent, Response.Body, name, streamCts.Token, running).ConfigureAwait(false);
        }
        finally
        {
            await streamCts.CancelAsync().ConfigureAwait(false);
            await guard.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A channel name as Jellyfin lists it, for comparing names. The playlist turns commas into spaces and puts a
    /// no-break space after a leading number ("5 on Pluto TV") so Jellyfin doesn't cut it off as a channel number,
    /// so Jellyfin's name has a no-break space where ours has a plain one. Any run of spaces counts as one space.
    /// </summary>
    internal static string Listed(string? n) =>
        string.Join(' ', (n ?? string.Empty).Replace(',', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>How long a stream may run with no one watching its channel and nothing recording.</summary>
    internal static TimeSpan UnwatchedLimit { get; set; } = TimeSpan.FromMinutes(2);

    private async Task StopWhenUnwatchedAsync(string name, CancellationTokenSource stream, ActiveStream running)
    {
        var check = TimeSpan.FromSeconds(30);
        var unwatchedSince = DateTime.UtcNow;
        try
        {
            while (true)
            {
                await Task.Delay(check, stream.Token).ConfigureAwait(false);
                if (await InUseAsync(name, stream.Token).ConfigureAwait(false))
                {
                    unwatchedSince = DateTime.UtcNow;
                    running.IdleSince = null;
                }
                else
                {
                    running.IdleSince ??= unwatchedSince;
                }

                if (running.IdleSince != null && DateTime.UtcNow - unwatchedSince >= UnwatchedLimit)
                {
                    _logger.LogInformation(
                        "Pluto stream for {Channel}: no one is watching this channel and nothing is recording; stopping it", name);
                    Activity.Add(ActivityKind.Stream, "Nobody is watching or recording; stopping", name);
                    await stream.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> InUseAsync(string name, CancellationToken ct)
    {
        try
        {
            var ours = Listed(name);
            var known = _store.GetChannels().Select(c => Listed(c.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var playing = _sessions.Sessions
                .Where(s => s.NowPlayingItem?.Type == Jellyfin.Data.Enums.BaseItemKind.TvChannel)
                .Select(s => Listed(s.NowPlayingItem.Name));

            // A channel name we don't recognise (renamed in Jellyfin, say) might be this stream: keep it then.
            if (playing.Any(p => string.Equals(p, ours, StringComparison.OrdinalIgnoreCase) || !known.Contains(p)))
            {
                return true;
            }

            // Only a recording of this channel keeps it going (before 1.1.12 any recording kept every stream alive).
            // A recording whose channel we can't name might be this one: keep it then.
            var recordings = await RecordingNowAsync(ct).ConfigureAwait(false);
            return recordings.Any(r => string.Equals(r.Channel, ours, StringComparison.OrdinalIgnoreCase) || !known.Contains(r.Channel));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // If Jellyfin can't tell us, assume the stream is wanted.
            _logger.LogDebug(ex, "Could not check whether Live TV is in use");
            return true;
        }
    }

    /// <summary>Jellyfin's Live TV recordings in progress right now: channel name (as Jellyfin lists it), programme, end.</summary>
    private async Task<List<(string Channel, string Title, DateTime? Ends)>> RecordingNowAsync(CancellationToken ct)
    {
        var timers = await _liveTv.GetTimers(new TimerQuery(), ct).ConfigureAwait(false);
        return timers.Items
            .Where(t => t.Status == RecordingStatus.InProgress)
            .Select(t => (
                Channel: Listed(t.ChannelName),
                Title: t.Name ?? string.Empty,
                Ends: t.EndDate == default ? (DateTime?)null : t.EndDate.AddSeconds(Math.Max(0, t.PostPaddingSeconds))))
            .ToList();
    }

    // ---- admin endpoints (settings page) ----

    /// <summary>The plugin's activity log (last 1000 entries), newer than <paramref name="after"/>.</summary>
    [HttpGet("Activity")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult GetActivity([FromQuery] long after = 0) =>
        Ok(Activity.Since(after).Select(e => new { e.Id, e.Time, Kind = e.Kind.ToString(), e.Channel, e.Message }));

    /// <summary>
    /// The Pluto streams running right now, with who is watching each (Jellyfin sessions playing that channel).
    /// A stream with no one watching is usually a recording, or one the idle guard is about to stop.
    /// </summary>
    [HttpGet("Streams")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> GetStreams(CancellationToken ct)
    {
        List<(string Channel, string Title, DateTime? Ends)>? recordings;
        try
        {
            recordings = await RecordingNowAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read Live TV recordings");
            recordings = null;
        }

        var playing = _sessions.Sessions
            .Where(s => s.NowPlayingItem?.Type == Jellyfin.Data.Enums.BaseItemKind.TvChannel)
            .Select(s => new
            {
                Channel = Listed(s.NowPlayingItem.Name),
                Who = string.IsNullOrEmpty(s.DeviceName) ? (s.UserName ?? "Someone") : $"{s.UserName ?? "Someone"} ({s.DeviceName})"
            })
            .ToList();
        var now = DateTime.UtcNow;
        var streams = ActiveStreams.List().Select(s =>
        {
            var (pid, cpu) = s.Ffmpeg();
            return new
            {
                s.Name,
                s.Region,
                s.Started,
                Seconds = (long)(now - s.Started).TotalSeconds,
                FfmpegPid = pid,
                FfmpegCpu = cpu,
                Watchers = playing.Where(p => string.Equals(p.Channel, Listed(s.Name), StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Who).Distinct().ToList(),
                Recording = recordings?.Where(r => string.Equals(r.Channel, Listed(s.Name), StringComparison.OrdinalIgnoreCase))
                    .Select(r => new { r.Title, r.Ends }).ToList(),
                IdleSeconds = s.IdleSince is { } idle ? (long?)(now - idle).TotalSeconds : null
            };
        }).ToList();
        return Ok(new
        {
            Streams = streams,
            FfmpegCpu = streams.Sum(s => s.FfmpegCpu ?? 0),
            JellyfinCpu = ActiveStreams.JellyfinPercent(),
            MachineCpu = ActiveStreams.MachinePercent(),
            Cores = Environment.ProcessorCount,
            RecordingsKnown = recordings != null,
            IdleLimitSeconds = (long)UnwatchedLimit.TotalSeconds
        });
    }

    [HttpPost("Activity/Clear")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult ClearActivity()
    {
        Activity.Clear();
        return Ok();
    }

    [HttpGet("Defaults")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Defaults() => Ok(new
    {
        KnownRegions = PlutoDefaults.KnownRegions,
        BootUrl = PlutoDefaults.BootUrl,
        BootParameters = PlutoDefaults.BootParameters,
        ChannelsUrl = PlutoDefaults.ChannelsUrl,
        GuideChannelsUrl = PlutoDefaults.GuideChannelsUrl,
        CategoriesUrl = PlutoDefaults.CategoriesUrl,
        StreamTemplate = PlutoDefaults.StreamTemplate,
        UserAgent = PlutoDefaults.UserAgent
    });

    /// <summary>Tries the currently saved data sources and reports what each one returned.</summary>
    [HttpPost("TestSources")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> TestSources(CancellationToken ct)
    {
        var lines = new List<string>();
        var region = ChannelStore.ParseRegions(Cfg.Regions)[0];
        Models.PlutoSession session;
        try
        {
            session = await _client.OpenSessionAsync(region, Cfg.ClientId, ct).ConfigureAwait(false);
            lines.Add($"Session: OK (stream server {session.Stitcher})");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return Ok(new { Ok = false, Lines = new[] { "Session: FAILED - " + ex.Message } });
        }

        var ok = true;
        try
        {
            var channels = await _client.FetchChannelsAsync(region, session, 1, ct).ConfigureAwait(false);
            lines.Add($"Channels: {channels.Count} found, {channels.Sum(c => c.Programmes.Count)} guide entries");
            ok &= channels.Count > 0;
            if (channels.Count > 0)
            {
                lines.Add("Example stream URL: " + HealthChecker.Sanitize(_client.BuildStreamUrl(session, channels[0].PlutoId)));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            ok = false;
            lines.Add("Channels: FAILED - " + ex.Message);
        }

        var (map, note) = await _client.FetchCategoriesAsync(region, session, ct).ConfigureAwait(false);
        lines.Add("Categories: " + (map != null ? note : "not available (" + note + ") - channels keep their own category"));
        return Ok(new { Ok = ok, Lines = lines });
    }

    [HttpGet("Status")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Status()
    {
        var cfg = Cfg;
        var health = _store.GetHealth();
        var (lastRefresh, lastRun) = _store.GetRunInfo();
        var channels = _store.GetViews(cfg).Select(v =>
        {
            health.TryGetValue(v.Channel.Key, out var h);
            string state;
            if (!v.Included)
            {
                state = "available";
            }
            else if (ChannelStore.IsHidden(cfg, health, v.Channel.Key))
            {
                state = "hidden";
            }
            else if (h != null && h.LastChecked != null)
            {
                state = h.Healthy ? "working" : "failing";
            }
            else
            {
                state = "pending";
            }

            return new
            {
                v.Channel.Key,
                v.Channel.Name,
                v.Channel.Region,
                v.Group,
                Logo = v.Channel.HasLogo ? v.Channel.Logo : null,
                v.Channel.Summary,
                v.Included,
                v.Overridden,
                State = state,
                Failures = h?.ConsecutiveFailures ?? 0,
                Error = v.Included ? (h?.LastAttemptError ?? h?.LastError) : null
            };
        }).ToList();

        return Ok(new
        {
            Running = _service.IsRunning,
            InLiveTv = _registrar.IsRegistered(),
            IconVersion = IconGenerator.Version,
            Progress = _service.Progress,
            Phase = _service.Phase,
            LastRefresh = lastRefresh,
            LastRun = lastRun,
            Channels = channels
        });
    }

    public class SelectRequest
    {
        public List<string> Keys { get; set; } = new();

        /// <summary>true = include, false = exclude, null = follow the filters again.</summary>
        public bool? Include { get; set; }
    }

    /// <summary>Includes/excludes channels from the checked and exported lineup (the checkboxes in the table).</summary>
    [HttpPost("Select")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Select([FromBody] SelectRequest request)
    {
        _store.SetSelection(request.Keys ?? new List<string>(), request.Include);
        return Ok(new { Changed = request.Keys?.Count ?? 0 });
    }

    [HttpPost("Refresh")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Refresh()
    {
        if (_service.IsRunning)
        {
            return Ok(new { Started = false, Message = "A refresh is already running." });
        }

        // Run it as the scheduled task so it shows with a progress bar on the dashboard and under Scheduled Tasks.
        _taskManager.QueueScheduledTask<ScheduledTasks.RefreshTask>();
        return Ok(new { Started = true, Message = "Refresh started. Channel checks take a few minutes." });
    }
}
