using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.PlutoTV.Configuration;

/// <summary>Built-in data sources. A blank setting in the plugin configuration means "use these".</summary>
public static class PlutoDefaults
{
    public const string BootUrl = "https://boot.pluto.tv/v4/start";

    public const string BootParameters =
        "appName=web\nappVersion=9.1.0\ndeviceVersion=145.0.0\ndeviceModel=web\ndeviceMake=chrome\ndeviceType=web\n"
        + "clientModelNumber=1.0.0\nserverSideAds=false\ndrmCapabilities=widevine:L3\nblockingMode=\nnotificationVersion=1\nappLaunchCount=0";

    public const string ChannelsUrl = "https://api.pluto.tv/v2/channels";

    public const string GuideChannelsUrl = "https://service-channels.clusters.pluto.tv/v2/guide/channels";

    public const string CategoriesUrl = "https://service-channels.clusters.pluto.tv/v2/guide/categories";

    /// <summary>Regions (and a located IP for each) listed from the old scraper's mapping; may go stale over time.</summary>
    public const string KnownRegions =
        "es,103.41.236.1\nus,45.50.96.71\nuk,109.74.192.2\nfr,102.129.65.1\nde,101.33.10.1\nit,102.165.10.1\nbr,103.14.27.1\nca,102.129.158.1";

    public const string StreamTemplate = "{host}/v2/stitch/hls/channel/{id}/master.m3u8?{query}";

    public const string UserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36";
}

/// <summary>The channel numbering schemes.</summary>
public static class ChannelNumberings
{
    /// <summary>Pluto's own channel numbers.</summary>
    public const string Pluto = "Pluto";

    /// <summary>1, 2, 3... over the published channels, in alphabetical order.</summary>
    public const string Sequential = "Sequential";
}

public class PluginConfiguration : BasePluginConfiguration
{
    public PluginConfiguration()
    {
        ClientId = Guid.NewGuid().ToString();
        AccessKey = Guid.NewGuid().ToString("N");
    }

    /// <summary>Client id sent to Pluto when opening a session.</summary>
    public string ClientId { get; set; }

    /// <summary>Secret appended to the playlist/guide/stream URLs so only your server can use them.</summary>
    public string AccessKey { get; set; }

    /// <summary>
    /// One region per line (or separated by ';'): "code" or "code,ip".
    /// "local" (or no ip) uses the server's own address. For other countries give an IP address
    /// located in that country.
    /// </summary>
    public string Regions { get; set; } = "local";

    /// <summary>Optional base URL Jellyfin should use to reach this plugin, e.g. http://127.0.0.1:8096.</summary>
    public string ServerBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// With repackaging on: "Copy" passes the picture through untouched (no CPU cost); "720p" or "1080p" re-encode
    /// every piece to that one size, for servers whose own transcoding jams when Pluto switches picture size.
    /// </summary>
    public string VideoMode { get; set; } = "Copy";

    /// <summary>Stop Jellyfin re-encoding a channel for a player when the server can't do it in real time, and show a message.</summary>
    public bool StopHeavyTranscodes { get; set; } = true;

    /// <summary>Save the subtitles of channels that have them as an .srt file next to each recording.</summary>
    public bool SaveRecordingSubtitles { get; set; } = true;

    /// <summary>After each plugin refresh, clear Jellyfin's saved guide and run its Refresh Guide task.</summary>
    public bool RefreshJellyfinGuide { get; set; } = true;

    /// <summary>Troubleshooting: save the decrypted stream pieces of each tuned channel to Jellyfin's cache folder.</summary>
    public bool CaptureStreams { get; set; }

    /// <summary>Send channel numbers to Jellyfin. Off: Jellyfin lists the channels by name.</summary>
    public bool ShowChannelNumbers { get; set; }

    /// <summary>"Pluto" (Pluto's own channel numbers) or "Sequential" (1, 2, 3... in alphabetical order).</summary>
    public string ChannelNumbering { get; set; } = ChannelNumberings.Pluto;

    /// <summary>Added to every number the numbering scheme gives (not to numbers set by hand).</summary>
    public int ChannelNumberOffset { get; set; }

    /// <summary>Numbers set by hand in the Channels tab, one <c>channelKey=number</c> each. They replace the scheme's.</summary>
    public string[] ChannelNumberOverrides { get; set; } = Array.Empty<string>();

    /// <summary>Channel list changes made in the Channels tab that Jellyfin hasn't picked up yet: they wait for its next guide refresh.</summary>
    public string[] PendingChannelChanges { get; set; } = Array.Empty<string>();

    /// <summary>"genre" or "region".</summary>
    public string GroupBy { get; set; } = "genre";

    // ---- Data sources (blank = built-in default, see PlutoDefaults) ----

    /// <summary>Session start endpoint (returns the token and the stream server).</summary>
    public string BootUrl { get; set; } = string.Empty;

    /// <summary>Query parameters sent to the session endpoint, one <c>name=value</c> per line. clientID is added automatically.</summary>
    public string BootParameters { get; set; } = string.Empty;

    /// <summary>Channel list with embedded guide data. start/stop are appended.</summary>
    public string ChannelsUrl { get; set; } = string.Empty;

    /// <summary>Fallback channel list (no guide data), used when the main one returns nothing.</summary>
    public string GuideChannelsUrl { get; set; } = string.Empty;

    /// <summary>Pluto's category lists.</summary>
    public string CategoriesUrl { get; set; } = string.Empty;

    /// <summary>Also list the channels of every known region (as "Available"), not just your own.</summary>
    public bool FetchAllRegions { get; set; } = true;

    /// <summary>Known regions to list, one <c>code,ip</c> per line. Blank = built-in list.</summary>
    public string KnownRegions { get; set; } = string.Empty;

    /// <summary>Stream URL pattern. Placeholders: {host} {id} {query}.</summary>
    public string StreamTemplate { get; set; } = string.Empty;

    /// <summary>User-Agent sent to Pluto and its stream servers.</summary>
    public string UserAgent { get; set; } = string.Empty;

    /// <summary>Use Pluto's own category list (Movies, Kids, Sports...) instead of the per-channel category field.</summary>
    public bool UsePlutoCategories { get; set; } = true;

    /// <summary>
    /// Manual group overrides, one per line: <c>regex =&gt; Group name</c>. The regex is matched against the
    /// channel name; the first matching line wins. Example: <c>(?i)^(Mayday|Wildest) =&gt; Documentaries</c>.
    /// </summary>
    public string CategoryRules { get; set; } = string.Empty;

    /// <summary>Regex; channels whose group matches are dropped.</summary>
    public string ExcludeGroups { get; set; } = string.Empty;

    /// <summary>Regex; channels whose name matches are dropped.</summary>
    public string ExcludeChannels { get; set; } = string.Empty;

    /// <summary>How many hours of guide data to fetch.</summary>
    public int GuideHours { get; set; } = 48;

    /// <summary>
    /// Put each programme's picture in the guide. Jellyfin downloads and stores every programme picture on each
    /// Refresh Guide (thousands a day), which is most of that task's time on a small server.
    /// Off by default: programmes then show their channel's logo (see ChannelLogos).
    /// </summary>
    public bool GuideProgrammePictures { get; set; }

    public bool HealthChecksEnabled { get; set; } = true;

    /// <summary>Experimental: also run Jellyfin's ffmpeg on each stream. The built-in video check does not need it.</summary>
    public bool DeepCheckWithFfmpeg { get; set; }

    /// <summary>Save the details Jellyfin needs of each checked channel, so that opening it the first time is fast too.</summary>
    public bool SaveDetailsAhead { get; set; } = true;

    /// <summary>Treat a "finished" (VOD) playlist on a live channel as a failure (Pluto's "not available" slate).</summary>
    public bool TreatEndlistAsFailure { get; set; } = true;

    /// <summary>Consecutive failed checks before a channel is hidden.</summary>
    public int FailureThreshold { get; set; } = 2;

    public bool ExcludeFailingChannels { get; set; } = true;

    public int CheckConcurrency { get; set; } = 4;

    // ---- Duplicate check (shared with the BBC and Plex TV plugins) ----

    /// <summary>Leave out channels that a higher-priority tuner in Live TV already has working.</summary>
    public bool DuplicateCheck { get; set; } = true;

    /// <summary>Sources, highest priority first, one per line.</summary>
    public string DuplicatePriority { get; set; } = Jellyfin.Plugin.Shared.LiveTvDedupe.DedupeSettings.DefaultPriority;

    /// <summary>Only skip when the higher-priority copy works.</summary>
    public bool DuplicateRequireWorking { get; set; } = true;

    /// <summary>"Strict" or "Loose" name matching.</summary>
    public string DuplicateMatching { get; set; } = "Strict";

    /// <summary>Also match similar names when they show the same programmes.</summary>
    public bool DuplicateCompareSchedules { get; set; } = true;

    /// <summary>Channel names never skipped, one per line.</summary>
    public string DuplicateAlwaysKeep { get; set; } = string.Empty;

    /// <summary>Channel names always skipped, one per line.</summary>
    public string DuplicateAlwaysSkip { get; set; } = string.Empty;

    /// <summary>Ids of the tuner and guide entries the plugin adds to Live TV, so it can update its own entries instead of duplicating them.</summary>
    public string RegisteredTunerId { get; set; } = string.Empty;

    public string RegisteredListingId { get; set; } = string.Empty;

    /// <summary>Which one-off settings upgrades have run (1 = 1.1.4: 48 hours of guide, daily 3am refresh).</summary>
    public int SettingsVersion { get; set; }
}
