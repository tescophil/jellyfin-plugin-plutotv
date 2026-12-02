using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.PlutoTV.Configuration;
using Jellyfin.Plugin.PlutoTV.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>A channel as it will be published: final number and group applied.</summary>
/// <summary>Included = will be checked and exported; Overridden = set by hand in the table rather than by the filters.</summary>
public record ChannelView(PlutoChannel Channel, int Number, string Group, bool Included, bool Overridden);

/// <summary>Holds the last fetched channels + health results and persists them next to the plugin config.</summary>
public class ChannelStore
{
    private readonly object _lock = new();
    private readonly ILogger<ChannelStore> _logger;
    private StoredState _state = new();
    private bool _loaded;

    public ChannelStore(ILogger<ChannelStore> logger)
    {
        _logger = logger;
    }

    public static List<RegionSpec> ParseRegions(string? text)
    {
        var list = new List<RegionSpec>();
        var parts = (text ?? "local").Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var bits = part.Split(',', 2, StringSplitOptions.TrimEntries);
            var code = Regex.Replace(bits[0].ToLowerInvariant(), "[^a-z0-9_-]", string.Empty);
            if (code.Length == 0 || list.Any(r => r.Code == code))
            {
                continue;
            }

            var ip = bits.Length > 1 && bits[1].Length > 0 ? bits[1] : null;
            list.Add(new RegionSpec(code, ip));
        }

        if (list.Count == 0)
        {
            list.Add(new RegionSpec("local", null));
        }

        return list;
    }

    /// <summary>Your regions plus (optionally) every known region.</summary>
    public static List<RegionSpec> AllRegions(PluginConfiguration cfg)
    {
        var list = ParseRegions(cfg.Regions);
        if (cfg.FetchAllRegions)
        {
            var known = string.IsNullOrWhiteSpace(cfg.KnownRegions) ? PlutoDefaults.KnownRegions : cfg.KnownRegions;
            foreach (var r in ParseRegions(known))
            {
                if (!list.Any(x => x.Code == r.Code))
                {
                    list.Add(r);
                }
            }
        }

        return list;
    }

    private string FilePath => Path.Combine(Plugin.Instance!.DataFolderPath, "state.json");

    private void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            try
            {
                if (File.Exists(FilePath))
                {
                    _state = JsonSerializer.Deserialize<StoredState>(File.ReadAllText(FilePath)) ?? new StoredState();
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                _logger.LogWarning(ex, "Could not read stored Pluto state; starting empty");
            }
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Plugin.Instance!.DataFolderPath);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state));
            File.Move(tmp, FilePath, true);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not save Pluto state");
        }
    }

    public List<PlutoChannel> GetChannels()
    {
        EnsureLoaded();
        lock (_lock)
        {
            return _state.Channels.ToList();
        }
    }

    public Dictionary<string, ChannelHealth> GetHealth()
    {
        EnsureLoaded();
        lock (_lock)
        {
            return _state.Health.ToDictionary(k => k.Key, v => v.Value);
        }
    }

    public (DateTimeOffset? LastRefresh, RunSummary? LastRun) GetRunInfo()
    {
        EnsureLoaded();
        lock (_lock)
        {
            return (_state.LastRefresh, _state.LastRun);
        }
    }

    public Dictionary<string, bool> GetSelections()
    {
        EnsureLoaded();
        lock (_lock)
        {
            return new Dictionary<string, bool>(_state.Selections);
        }
    }

    /// <summary>include = true/false forces a channel in/out; null goes back to following the filters.</summary>
    public void SetSelection(IEnumerable<string> keys, bool? include)
    {
        EnsureLoaded();
        lock (_lock)
        {
            foreach (var key in keys)
            {
                if (include == null)
                {
                    _state.Selections.Remove(key);
                }
                else
                {
                    _state.Selections[key] = include.Value;
                }
            }

            Save();
        }
    }

    public void ReplaceChannels(List<PlutoChannel> channels, PluginConfiguration cfg)
    {
        EnsureLoaded();
        lock (_lock)
        {
            _state.Channels = channels;
            _state.LastRefresh = DateTimeOffset.UtcNow;
            var keys = channels.Select(c => c.Key).ToHashSet();
            foreach (var stale in _state.Health.Keys.Where(k => !keys.Contains(k)).ToList())
            {
                _state.Health.Remove(stale);
            }

            foreach (var stale in _state.Selections.Keys.Where(k => !keys.Contains(k)).ToList())
            {
                _state.Selections.Remove(stale);
            }

            // Keep the stored guide small: only channels that are included need programme data.
            var keep = BuildViews(cfg, channels, _state.Selections).Where(v => v.Included).Select(v => v.Channel.Key).ToHashSet();
            foreach (var dropped in channels.Where(ch => !keep.Contains(ch.Key)))
            {
                dropped.Programmes = new List<PlutoProgramme>();
            }

            Save();
        }
    }

    public void ApplyHealth(Dictionary<string, (bool Ok, string? Error)> results, bool applyVerdict)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (key, (ok, error)) in results)
            {
                if (!_state.Health.TryGetValue(key, out var h))
                {
                    h = new ChannelHealth();
                    _state.Health[key] = h;
                }

                h.LastAttemptOk = ok;
                h.LastAttemptError = ok ? null : error;
                if (!applyVerdict)
                {
                    continue;
                }

                h.LastChecked = now;
                if (ok)
                {
                    h.Healthy = true;
                    h.ConsecutiveFailures = 0;
                    h.LastOk = now;
                    h.LastError = null;
                }
                else
                {
                    h.Healthy = false;
                    var threshold = Math.Max(1, Plugin.Instance!.Configuration.FailureThreshold);
                    h.ConsecutiveFailures += IsDefinitive(error) ? threshold : 1;
                    h.LastError = error;
                }
            }

            Save();
        }
    }

    /// <summary>Verdicts that are not flukes: an empty/finished playlist or a missing channel.</summary>
    private static bool IsDefinitive(string? error) =>
        error != null
        && (error.StartsWith("playlist has no segments", StringComparison.Ordinal)
            || error.StartsWith("playlist is finished", StringComparison.Ordinal)
            || error.StartsWith("HTTP 404", StringComparison.Ordinal)
            || error.StartsWith("HTTP 410", StringComparison.Ordinal));

    public void SetRun(RunSummary run)
    {
        EnsureLoaded();
        lock (_lock)
        {
            _state.LastRun = run;
            Save();
        }
    }

    /// <summary>All channels with final numbers/groups and whether each is included, regardless of health.</summary>
    public List<ChannelView> GetNumbered(PluginConfiguration cfg) => BuildViews(cfg, GetChannels(), GetSelections());

    private static List<ChannelView> BuildViews(PluginConfiguration cfg, List<PlutoChannel> channels, IReadOnlyDictionary<string, bool> selections)
    {
        var regionOrder = AllRegions(cfg).Select(r => r.Code).ToList();
        int RegionIndex(string code)
        {
            var i = regionOrder.IndexOf(code);
            return i < 0 ? int.MaxValue : i;
        }

        var ordered = channels
            .OrderBy(c => RegionIndex(c.Region))
            .ThenBy(c => c.Number)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var start = cfg.ChannelNumberStart;
        var byRegion = string.Equals(cfg.GroupBy, "region", StringComparison.OrdinalIgnoreCase);
        var rules = ParseRules(cfg.CategoryRules);
        var myRegions = ParseRegions(cfg.Regions).Select(r => r.Code).ToHashSet();
        var groupRx = BuildRegex(cfg.ExcludeGroups);
        var nameRx = BuildRegex(cfg.ExcludeChannels);

        string GroupOf(PlutoChannel c)
        {
            foreach (var (rx, group) in rules)
            {
                try
                {
                    if (rx.IsMatch(c.Name))
                    {
                        return group;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                }
            }

            return c.Group;
        }

        var result = new List<ChannelView>(ordered.Count);
        var counter = 0;
        foreach (var c in ordered)
        {
            var group = byRegion ? c.Region.ToUpperInvariant() : GroupOf(c);
            var byFilters = myRegions.Contains(c.Region)
                            && !(groupRx != null && groupRx.IsMatch(group))
                            && !(nameRx != null && nameRx.IsMatch(c.Name));
            var overridden = selections.TryGetValue(c.Key, out var forced);
            var included = overridden ? forced : byFilters;
            var number = c.Number;
            if (included)
            {
                if (start > 0)
                {
                    number = start + counter;
                }

                counter++;
            }

            result.Add(new ChannelView(c, number, group, included, overridden));
        }

        return result;
    }

    /// <summary>Channels to publish: included and not hidden for failing.</summary>
    public List<ChannelView> GetVisible(PluginConfiguration cfg, string? region)
    {
        var health = GetHealth();
        return GetNumbered(cfg).Where(v =>
            v.Included
            && (string.IsNullOrEmpty(region) || string.Equals(v.Channel.Region, region, StringComparison.OrdinalIgnoreCase))
            && !IsHidden(cfg, health, v.Channel.Key)).ToList();
    }

    public static bool IsHidden(PluginConfiguration cfg, Dictionary<string, ChannelHealth> health, string key) =>
        cfg.ExcludeFailingChannels
        && health.TryGetValue(key, out var h)
        && h.ConsecutiveFailures >= Math.Max(1, cfg.FailureThreshold);

    private static List<(Regex Rx, string Group)> ParseRules(string? text)
    {
        var list = new List<(Regex, string)>();
        foreach (var line in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var i = line.LastIndexOf("=>", StringComparison.Ordinal);
            if (i <= 0 || line.StartsWith('#'))
            {
                continue;
            }

            var group = line[(i + 2)..].Trim();
            var rx = BuildRegex(line[..i].Trim());
            if (rx != null && group.Length > 0)
            {
                list.Add((rx, group));
            }
        }

        return list;
    }

    private static Regex? BuildRegex(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }

        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
