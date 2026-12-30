using Jellyfin.Plugin.PlutoTV.Services;
using Jellyfin.Plugin.Shared.LiveTvRetry;
using Jellyfin.Plugin.Shared.Subtitles;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PlutoTV;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<PlutoClient>();
        serviceCollection.AddSingleton<ChannelStore>();
        serviceCollection.AddSingleton<HealthChecker>();
        serviceCollection.AddSingleton<PlaylistBuilder>();
        serviceCollection.AddSingleton<PlutoService>();
        serviceCollection.AddSingleton(new StreamSource
        {
            Name = "Pluto",
            UserAgent = () => PlutoClient.UserAgent,
            CaptureFolder = "plutotv-capture",
            Sanitize = PlutoClient.Sanitize,
            VideoMode = () => Plugin.Instance?.Configuration.VideoMode,
            CaptureStreams = () => Plugin.Instance?.Configuration.CaptureStreams == true
        });
        serviceCollection.AddSingleton<StreamRemuxer>();
        serviceCollection.AddSingleton<FirstOpen>();
        serviceCollection.AddSingleton(new SubtitleStore(() => Plugin.Instance?.StateFile("subtitles.json")));
        StreamStats.Location = () => Plugin.Instance!.StateFile("stream-stats.json");
        serviceCollection.AddSingleton<GuideRefresher>();
        serviceCollection.AddSingleton<LiveTvRegistrar>();
        serviceCollection.AddHostedService<LiveTvStartup>();
        serviceCollection.AddSingleton(new RecordingSubtitlesOptions
        {
            Enabled = () => Plugin.Instance?.Configuration.SaveRecordingSubtitles == true,
            Folder = () => Path.Combine(Plugin.Instance!.StateFolder, "recording-subtitles"),
            Note = (message, channel, problem) => Activity.Add(problem ? ActivityKind.Warning : ActivityKind.Stream, message, channel)
        });
        serviceCollection.AddHostedService<RecordingSubtitles>();

        // Keeps a browser's retry of one of the plugin's channels from turning into a full re-encode.
        var retry = new CopyOnRetryFilter(LiveTvRegistrar.PlaylistPath, (message, channel) => Activity.Add(ActivityKind.Stream, message, channel));
        serviceCollection.Configure<MvcOptions>(o => o.Filters.Add(retry));
    }
}
