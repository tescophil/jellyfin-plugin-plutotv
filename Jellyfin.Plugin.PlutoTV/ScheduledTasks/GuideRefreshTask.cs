using Jellyfin.Plugin.PlutoTV.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.PlutoTV.ScheduledTasks;

/// <summary>
/// Fetches fresh guide data from Pluto every day at 3pm, 12 hours after the 3am full refresh, without the stream
/// checks that refresh does.
/// </summary>
/// <remarks>
/// Pluto only hands out about 12 hours of guide however many are asked for, so the 3am refresh alone leaves the
/// guide empty from mid-afternoon. Jellyfin's own Refresh Guide task cannot help: it only re-reads what the plugin
/// already has.
/// </remarks>
public class GuideRefreshTask : IScheduledTask
{
    private readonly PlutoService _service;
    private readonly GuideRefresher _guide;
    private readonly LiveTvRegistrar _registrar;

    public GuideRefreshTask(PlutoService service, GuideRefresher guide, LiveTvRegistrar registrar)
    {
        _service = service;
        _guide = guide;
        _registrar = registrar;
    }

    public string Name => "Refresh Pluto TV guide";

    public string Key => "PlutoTvGuideRefresh";

    public string Description =>
        "Fetches the latest Pluto TV guide data (Pluto only gives about 12 hours at a time). Does not check streams.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _service.RefreshAsync(false, progress, cancellationToken).ConfigureAwait(false);
        _registrar.Ensure();
        if (Plugin.Instance!.Configuration.RefreshJellyfinGuide)
        {
            _guide.Run();
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(15).Ticks
        };
    }
}
