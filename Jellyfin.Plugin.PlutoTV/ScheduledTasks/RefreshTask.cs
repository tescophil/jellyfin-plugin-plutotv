using Jellyfin.Plugin.PlutoTV.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.PlutoTV.ScheduledTasks;

/// <summary>Keeps channels, guide and stream health fresh. Runs at startup and every few hours.</summary>
public class RefreshTask : IScheduledTask
{
    private readonly PlutoService _service;

    public RefreshTask(PlutoService service)
    {
        _service = service;
    }

    public string Name => "Refresh Pluto TV channels and check streams";

    public string Key => "PlutoTvRefresh";

    public string Description =>
        "Fetches Pluto TV channels and guide data and checks that each channel is really streaming video.";

    public string Category => "Live TV";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) =>
        _service.RefreshAsync(true, progress, cancellationToken);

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
