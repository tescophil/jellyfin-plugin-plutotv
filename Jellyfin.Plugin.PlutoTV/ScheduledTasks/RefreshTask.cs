using Jellyfin.Plugin.PlutoTV.Services;
using Jellyfin.Plugin.Shared.Guide;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.ScheduledTasks;

/// <summary>Keeps channels, guide and stream health fresh. Runs at startup and every day at 3am.</summary>
public class RefreshTask : IScheduledTask
{
    private readonly PlutoService _service;
    private readonly GuideRefresher _guide;
    private readonly LiveTvRegistrar _registrar;
    private readonly ILibraryManager _library;
    private readonly IConfigurationManager _config;
    private readonly ILogger<RefreshTask> _logger;

    public RefreshTask(PlutoService service, GuideRefresher guide, LiveTvRegistrar registrar, ILibraryManager library, IConfigurationManager config, ILogger<RefreshTask> logger)
    {
        _service = service;
        _guide = guide;
        _registrar = registrar;
        _library = library;
        _config = config;
        _logger = logger;
    }

    public string Name => "Refresh Pluto TV channels and check streams";

    /// <summary>The task's key.</summary>
    public const string TaskKey = "PlutoTvRefresh";

    public string Key => TaskKey;

    public string Description =>
        "Fetches Pluto TV channels and guide data and checks that each channel is really streaming video.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _service.RefreshAsync(true, progress, cancellationToken).ConfigureAwait(false);
        _registrar.Ensure();
        // Before Jellyfin's guide refresh, which would delete them one at a time.
        await EndedProgrammes.ClearAsync(_library, _config, LiveTvRegistrar.PlaylistPath, _logger, m => Activity.Add(ActivityKind.Refresh, m), cancellationToken).ConfigureAwait(false);

        if (Plugin.Instance!.Configuration.RefreshJellyfinGuide)
        {
            _guide.Run();
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger };
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
        };
    }
}
