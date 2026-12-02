using Jellyfin.Plugin.PlutoTV.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.PlutoTV;

/// <summary>Pluto TV live channels for Jellyfin, with stream health checking.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Pluto TV";

    public override Guid Id => Guid.Parse("b3c1d0a2-6f7e-4c59-9a41-2d8e5f7a1c33");

    public override string Description =>
        "Pluto TV live channels and guide for Live TV, with automatic stream health checks.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "PlutoTV",
            DisplayName = "Pluto TV",
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "live_tv"
        };
    }
}
