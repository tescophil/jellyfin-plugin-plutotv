using Jellyfin.Plugin.PlutoTV.Configuration;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Channel list changes Jellyfin hasn't picked up yet. They are saved straight away and wait for Jellyfin's next
/// guide refresh; the Channels tab lists them until then.
/// </summary>
public static class PendingChanges
{
    /// <summary>
    /// Notes changes and saves the settings without raising the configuration-changed event, so nothing refreshes.
    /// </summary>
    public static void Add(params string[] changes)
    {
        var plugin = Plugin.Instance!;
        var cfg = plugin.Configuration;
        cfg.PendingChannelChanges = (cfg.PendingChannelChanges ?? Array.Empty<string>()).Concat(changes).TakeLast(200).ToArray();
        plugin.SaveConfiguration();
    }

    /// <summary>The Lineup tab settings that change the channel list Jellyfin gets, as text, by setting name.</summary>
    public static Dictionary<string, string> LineupSettings(PluginConfiguration cfg) => new()
    {
        ["Show channel numbers"] = cfg.ShowChannelNumbers ? "on" : "off",
        ["Channel numbering"] = string.Equals(cfg.ChannelNumbering, ChannelNumberings.Sequential, StringComparison.OrdinalIgnoreCase)
            ? "sequential" : "Pluto TV's numbers",
        ["Channel number offset"] = cfg.ChannelNumberOffset.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Your regions"] = Norm(cfg.Regions),
        ["Group channels by"] = string.Equals(cfg.GroupBy, "region", StringComparison.OrdinalIgnoreCase) ? "region" : "category",
        ["Manual group overrides"] = Norm(cfg.CategoryRules),
        ["Exclude groups"] = Norm(cfg.ExcludeGroups),
        ["Exclude channels"] = Norm(cfg.ExcludeChannels),
        ["Duplicate check"] = cfg.DuplicateCheck ? "on" : "off",
        ["Duplicate priority"] = Norm(cfg.DuplicatePriority),
        ["Duplicate matching"] = Norm(cfg.DuplicateMatching),
        ["Duplicate schedules"] = cfg.DuplicateCompareSchedules ? "compared" : "not compared",
        ["Always keep"] = Norm(cfg.DuplicateAlwaysKeep),
        ["Always skip"] = Norm(cfg.DuplicateAlwaysSkip),
    };

    /// <summary>One line per Lineup setting that differs between two snapshots.</summary>
    public static List<string> Describe(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        var lines = new List<string>();
        foreach (var (name, value) in after)
        {
            if (before.TryGetValue(name, out var old) && old == value)
            {
                continue;
            }

            // Short values are shown; long text (regions, rules, regexes) is just said to have changed.
            lines.Add(value.Length is > 0 and <= 30 && !value.Contains('\n', StringComparison.Ordinal)
                ? $"{name}: {value}"
                : $"{name} changed");
        }

        return lines;
    }

    private static string Norm(string? text) => (text ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal).Trim();
}
