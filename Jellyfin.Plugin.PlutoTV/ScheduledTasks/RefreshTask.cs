using Jellyfin.Plugin.PlutoTV.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.PlutoTV.ScheduledTasks;

/// <summary>Keeps channels, guide and stream health fresh. Runs at startup and every few hours.</summary>
public class RefreshTask : IScheduledTask
{
    private readonly PlutoService _service;
    private readonly GuideRefresher _guide;

    public RefreshTask(PlutoService service, GuideRefresher guide)
    {
        _service = service;
        _guide = guide;
    }

    public string Name => "Refresh Pluto TV channels and check streams";

    public string Key => "PlutoTvRefresh";

    public string Description =>
        "Fetches Pluto TV channels and guide data and checks that each channel is really streaming video.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _service.RefreshAsync(true, progress, cancellationToken).ConfigureAwait(false);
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
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(6).Ticks
        };
    }
}
