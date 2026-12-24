using Jellyfin.Plugin.PlutoTV.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.PlutoTV.ScheduledTasks;

/// <summary>Keeps channels, guide and stream health fresh. Runs at startup and every day at 3am.</summary>
public class RefreshTask : IScheduledTask
{
    private readonly PlutoService _service;
    private readonly GuideRefresher _guide;
    private readonly LiveTvRegistrar _registrar;

    public RefreshTask(PlutoService service, GuideRefresher guide, LiveTvRegistrar registrar)
    {
        _service = service;
        _guide = guide;
        _registrar = registrar;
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
