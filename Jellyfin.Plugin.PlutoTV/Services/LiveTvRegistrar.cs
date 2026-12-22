using Jellyfin.Plugin.PlutoTV.Configuration;
using Jellyfin.Plugin.Shared.Guide;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Keeps an M3U tuner and an XMLTV guide entry for the plugin in Jellyfin's Live TV settings, so nobody has to
/// copy URLs or press a button. Runs at startup, after each plugin refresh and when the settings are saved.
/// </summary>
/// <remarks>
/// An existing tuner's URL is left alone unless it is wrong (old access key, or a different server URL override),
/// because Jellyfin derives channel ids from the tuner URL: changing it would replace every channel and lose
/// favourites and recording schedules.
/// </remarks>
public class LiveTvRegistrar
{
    public const string TunerName = "Pluto TV (plugin)";
    public const string PlaylistPath = "/PlutoTV/playlist.m3u";
    private const string GuidePath = "/PlutoTV/guide.xml";

    private readonly IServerConfigurationManager _serverConfig;
    private readonly IServerApplicationHost _host;
    private readonly ILogger<LiveTvRegistrar> _logger;
    private readonly object _lock = new();

    public LiveTvRegistrar(IServerConfigurationManager serverConfig, IServerApplicationHost host, ILogger<LiveTvRegistrar> logger)
    {
        _serverConfig = serverConfig;
        _host = host;
        _logger = logger;
    }

    private static PluginConfiguration Cfg => Plugin.Instance!.Configuration;

    /// <summary>The address Jellyfin uses to reach the plugin: the override if set, otherwise the server's local address.</summary>
    public string BaseUrl()
    {
        var configured = Cfg.ServerBaseUrl?.Trim().TrimEnd('/');
        return !string.IsNullOrEmpty(configured)
            ? configured
            : _host.GetApiUrlForLocalAccess(null, false).TrimEnd('/');
    }

    /// <summary>Adds the tuner and guide if they are missing and repairs them if they point at the wrong place.</summary>
    public void Ensure()
    {
        lock (_lock)
        {
            try
            {
                EnsureLocked();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not add Pluto TV to Jellyfin's Live TV settings");
                Activity.Add(ActivityKind.Error, "Could not add Pluto TV to Live TV: " + ex.Message);
            }
        }
    }

    private void EnsureLocked()
    {
        var cfg = Cfg;
        var key = Uri.EscapeDataString(cfg.AccessKey);
        var options = _serverConfig.GetConfiguration<LiveTvOptions>("livetv");
        var changed = false;

        bool OurTuner(TunerHostInfo t) =>
            t.Id == cfg.RegisteredTunerId || t.FriendlyName == TunerName
            || (t.Url ?? string.Empty).Contains(PlaylistPath, StringComparison.OrdinalIgnoreCase);
        bool OurListing(ListingsProviderInfo l) =>
            l.Id == cfg.RegisteredListingId
            || (l.Path ?? string.Empty).Contains(GuidePath, StringComparison.OrdinalIgnoreCase);

        // ---- tuner ----
        var allTuners = (options.TunerHosts ?? Array.Empty<TunerHostInfo>()).ToList();
        var ours = allTuners.Where(OurTuner).ToList();
        var tuner = ours.FirstOrDefault(t => t.Id == cfg.RegisteredTunerId) ?? ours.FirstOrDefault();
        if (ours.Count > 1)
        {
            // Two entries for the plugin would list every channel twice: keep one.
            allTuners.RemoveAll(t => OurTuner(t) && !ReferenceEquals(t, tuner));
            changed = true;
        }

        if (tuner == null)
        {
            tuner = new TunerHostInfo
            {
                Id = Guid.NewGuid().ToString("N"),
                Type = "m3u",
                FriendlyName = TunerName,
                Url = $"{BaseUrl()}{PlaylistPath}?key={key}"
            };
            allTuners.Add(tuner);
            changed = true;
            _logger.LogInformation("Added the Pluto TV tuner to Live TV: {Url}", Redact(tuner.Url));
            Activity.Add(ActivityKind.Setup, "Added the Pluto TV tuner to Live TV: " + Redact(tuner.Url));
        }
        else if (!UrlOk(tuner.Url, PlaylistPath, key, cfg))
        {
            tuner.Url = $"{BaseUrl()}{PlaylistPath}?key={key}";
            changed = true;
            _logger.LogInformation("Updated the Pluto TV tuner address in Live TV: {Url}", Redact(tuner.Url));
            Activity.Add(ActivityKind.Setup, "Updated the Pluto TV tuner address in Live TV: " + Redact(tuner.Url));
        }

        // The plugin paces the feed and cleans its timestamps itself. With Jellyfin's "Read input at native frame
        // rate" or "Ignore DTS" on (Ignore DTS is on for a new tuner), Jellyfin's ffmpeg stalls at Pluto's joins.
        if (tuner.IgnoreDts || tuner.ReadAtNativeFramerate)
        {
            tuner.IgnoreDts = false;
            tuner.ReadAtNativeFramerate = false;
            changed = true;
            Activity.Add(ActivityKind.Setup, "Turned off 'Ignore DTS' and 'Read input at native frame rate' on the Pluto TV tuner");
        }

        // The guide lives on the same address as the playlist.
        var baseOfTuner = BaseOf(tuner.Url, PlaylistPath) ?? BaseUrl();
        var guideUrl = $"{baseOfTuner}{GuidePath}?key={key}";

        // ---- guide ----
        var allListings = (options.ListingProviders ?? Array.Empty<ListingsProviderInfo>()).ToList();
        var oursL = allListings.Where(OurListing).ToList();
        var listing = oursL.FirstOrDefault(l => l.Id == cfg.RegisteredListingId) ?? oursL.FirstOrDefault();
        if (oursL.Count > 1)
        {
            allListings.RemoveAll(l => OurListing(l) && !ReferenceEquals(l, listing));
            changed = true;
        }

        if (listing == null)
        {
            listing = new ListingsProviderInfo { Id = Guid.NewGuid().ToString("N"), Type = "xmltv", EnableAllTuners = true, Path = guideUrl };
            allListings.Add(listing);
            changed = true;
            _logger.LogInformation("Added the Pluto TV guide to Live TV");
            Activity.Add(ActivityKind.Setup, "Added the Pluto TV guide to Live TV");
        }
        else if (!UrlOk(listing.Path, GuidePath, key, cfg)
                 || !listing.Path!.StartsWith(baseOfTuner + GuidePath, StringComparison.OrdinalIgnoreCase))
        {
            listing.Path = guideUrl;
            changed = true;
        }

        changed |= UseOwnWords(listing);

        if (changed)
        {
            options.TunerHosts = allTuners.ToArray();
            options.ListingProviders = allListings.ToArray();
            _serverConfig.SaveConfiguration("livetv", options);
        }

        if (cfg.RegisteredTunerId != tuner.Id || cfg.RegisteredListingId != listing.Id)
        {
            cfg.RegisteredTunerId = tuner.Id;
            cfg.RegisteredListingId = listing.Id;
            Plugin.Instance!.SaveConfiguration();
        }
    }

    /// <summary>
    /// Has Jellyfin look only for the words ProgrammeKinds writes. Its own lists count "documentary" as news and "family"
    /// as for children. A list that somebody has changed is left alone.
    /// </summary>
    private static bool UseOwnWords(ListingsProviderInfo listing)
    {
        var defaults = new ListingsProviderInfo();
        var words = new SectionWords();
        var changed = false;
        listing.NewsCategories = Pick(listing.NewsCategories, defaults.NewsCategories, words.News);
        listing.SportsCategories = Pick(listing.SportsCategories, defaults.SportsCategories, words.Sports);
        listing.KidsCategories = Pick(listing.KidsCategories, defaults.KidsCategories, words.Kids);
        listing.MovieCategories = Pick(listing.MovieCategories, defaults.MovieCategories, words.Movie);
        return changed;

        string[] Pick(string[]? current, string[] standard, string word)
        {
            if (current is { Length: > 0 } && !current.SequenceEqual(standard, StringComparer.OrdinalIgnoreCase))
            {
                return current;
            }

            changed |= current is not { Length: 1 } || current[0] != word;
            return new[] { word };
        }
    }

    /// <summary>Whether Jellyfin's Live TV currently has the plugin's tuner (for the settings page).</summary>
    public bool IsRegistered()
    {
        var options = _serverConfig.GetConfiguration<LiveTvOptions>("livetv");
        return (options.TunerHosts ?? Array.Empty<TunerHostInfo>())
            .Any(t => (t.Url ?? string.Empty).Contains(PlaylistPath, StringComparison.OrdinalIgnoreCase));
    }

    private static bool UrlOk(string? url, string path, string key, PluginConfiguration cfg)
    {
        if (string.IsNullOrEmpty(url) || !url.Contains(path, StringComparison.OrdinalIgnoreCase)
            || !url.Contains("key=" + key, StringComparison.Ordinal))
        {
            return false;
        }

        var configured = cfg.ServerBaseUrl?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(configured) || url.StartsWith(configured + path, StringComparison.OrdinalIgnoreCase);
    }

    private static string? BaseOf(string? url, string path)
    {
        var i = (url ?? string.Empty).IndexOf(path, StringComparison.OrdinalIgnoreCase);
        return i > 0 ? url![..i] : null;
    }

    private static string Redact(string? url)
    {
        var i = (url ?? string.Empty).IndexOf("key=", StringComparison.Ordinal);
        return i < 0 ? url ?? string.Empty : url![..(i + 4)] + "...";
    }
}
