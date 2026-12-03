using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// After a plugin refresh, makes Jellyfin load the new channels and guide straight away, so nobody has to run
/// (or schedule) Refresh Guide Data by hand.
/// </summary>
/// <remarks>
/// Jellyfin saves each downloaded XMLTV file under the guide provider's id and reuses it for up to an hour,
/// whatever the URL says, so a guide refresh soon after the plugin's own would still show the old guide. Deleting
/// that saved copy first forces a fresh download. The M3U playlist needs nothing: Jellyfin re-reads it on every
/// guide refresh. URLs are deliberately left alone, because Jellyfin derives channel ids from the tuner URL and
/// changing it would duplicate every channel.
/// </remarks>
public class GuideRefresher
{
    private const string JellyfinGuideTaskKey = "RefreshGuide";

    private readonly IServerConfigurationManager _serverConfig;
    private readonly IApplicationPaths _paths;
    private readonly ITaskManager _taskManager;
    private readonly ILogger<GuideRefresher> _logger;

    public GuideRefresher(
        IServerConfigurationManager serverConfig,
        IApplicationPaths paths,
        ITaskManager taskManager,
        ILogger<GuideRefresher> logger)
    {
        _serverConfig = serverConfig;
        _paths = paths;
        _taskManager = taskManager;
        _logger = logger;
    }

    public void Run()
    {
        var options = _serverConfig.GetConfiguration<LiveTvOptions>("livetv");
        var providers = (options.ListingProviders ?? Array.Empty<ListingsProviderInfo>())
            .Where(p => string.Equals(p.Type, "xmltv", StringComparison.OrdinalIgnoreCase)
                        && (p.Path ?? string.Empty).Contains("/PlutoTV/guide.xml", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (providers.Count == 0)
        {
            _logger.LogDebug("No Pluto TV guide provider in Live TV; not refreshing Jellyfin's guide");
            return;
        }

        foreach (var provider in providers)
        {
            var cached = Path.Join(_paths.CachePath, "xmltv", provider.Id + ".xml");
            try
            {
                if (File.Exists(cached))
                {
                    File.Delete(cached);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not delete Jellyfin's saved guide {File}", cached);
            }
        }

        var worker = _taskManager.ScheduledTasks.FirstOrDefault(t =>
            string.Equals(t.ScheduledTask.Key, JellyfinGuideTaskKey, StringComparison.OrdinalIgnoreCase));
        if (worker == null)
        {
            _logger.LogWarning("Jellyfin's Refresh Guide task was not found; run Refresh Guide Data by hand");
            return;
        }

        if (worker.State != TaskState.Idle)
        {
            // Already running: cancel it so it restarts and reads the new guide instead of the deleted copy.
            _taskManager.Cancel(worker);
        }

        _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions());
        _logger.LogInformation("Asked Jellyfin to refresh its Live TV guide with the new Pluto TV data");
        Activity.Add(ActivityKind.Refresh, "Asked Jellyfin to refresh its Live TV guide");
    }
}
