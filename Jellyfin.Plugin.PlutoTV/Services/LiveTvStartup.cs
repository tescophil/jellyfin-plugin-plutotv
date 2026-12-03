using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>Adds the plugin to Live TV when Jellyfin starts, and again whenever its settings are saved.</summary>
public class LiveTvStartup : IHostedService
{
    private readonly LiveTvRegistrar _registrar;

    public LiveTvStartup(LiveTvRegistrar registrar)
    {
        _registrar = registrar;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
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
}
