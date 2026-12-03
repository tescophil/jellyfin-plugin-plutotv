using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Adds the plugin to Live TV when Jellyfin starts, and again whenever its settings are saved. Also applies one-off
/// upgrades to settings saved by older versions.
/// </summary>
public class LiveTvStartup : IHostedService
{
    private readonly LiveTvRegistrar _registrar;
    private readonly ITaskManager _taskManager;

    public LiveTvStartup(LiveTvRegistrar registrar, ITaskManager taskManager)
    {
        _registrar = registrar;
        _taskManager = taskManager;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Activity.Add(ActivityKind.Info, "Plugin started");
        Upgrade();
        _registrar.Ensure();
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged += OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance != null)
        {
            Plugin.Instance.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    private void OnConfigurationChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e) => _registrar.Ensure();

    /// <summary>
    /// 1.1.4 made 48 hours of guide and one refresh a day at 3am the defaults. Settings still on the old defaults
    /// (24 hours; refresh at startup and every 6 hours) move to the new ones; anything changed by hand is kept.
    /// </summary>
    private void Upgrade()
    {
        var plugin = Plugin.Instance;
        if (plugin == null || plugin.Configuration.SettingsVersion >= 1)
        {
            return;
        }

        var cfg = plugin.Configuration;
        if (cfg.GuideHours == 24)
        {
            cfg.GuideHours = 48;
        }

        try
        {
            var worker = _taskManager.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask is ScheduledTasks.RefreshTask);
            var triggers = worker?.Triggers ?? Array.Empty<TaskTriggerInfo>();
            var oldDefault = triggers.Count == 2
                             && triggers.Any(t => t.Type == TaskTriggerInfoType.StartupTrigger)
                             && triggers.Any(t => t.Type == TaskTriggerInfoType.IntervalTrigger && t.IntervalTicks == TimeSpan.FromHours(6).Ticks);
            if (worker != null && oldDefault)
            {
                worker.Triggers = worker.ScheduledTask.GetDefaultTriggers().ToArray();
                Activity.Add(ActivityKind.Setup, "Channel refresh now runs at startup and every day at 3am");
            }
        }
        catch (Exception)
        {
            // Not worth failing startup over: the schedule can be changed under Scheduled Tasks.
        }

        cfg.SettingsVersion = 1;
        plugin.SaveConfiguration();
    }
}
