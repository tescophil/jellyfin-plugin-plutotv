using System.Text.Json;

namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>How often a channel has been streamed and when it last was.</summary>
public class ChannelStreamStats
{
    /// <summary>How many times Jellyfin has opened a stream of this channel.</summary>
    public int Count { get; set; }

    /// <summary>When the channel last streamed (start of the latest stream, or its end once it stops).</summary>
    public DateTime? Last { get; set; }
}

/// <summary>
/// Per-channel stream counts and last-streamed times for the Status tab, keyed by channel key ("{plutoId}-{region}").
/// Kept in a small file of its own (stream-stats.json in the plugin's state folder) so a stream starting doesn't
/// rewrite the much larger channel state.
/// </summary>
public static class StreamStats
{
    private static readonly object Lock = new();
    private static Dictionary<string, ChannelStreamStats>? _stats;

    private static string FilePath => Plugin.Instance!.StateFile("stream-stats.json");

    private static Dictionary<string, ChannelStreamStats> Loaded()
    {
        if (_stats != null)
        {
            return _stats;
        }

        _stats = new Dictionary<string, ChannelStreamStats>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(FilePath))
            {
                var read = JsonSerializer.Deserialize<Dictionary<string, ChannelStreamStats>>(File.ReadAllText(FilePath));
                if (read != null)
                {
                    foreach (var (k, v) in read)
                    {
                        _stats[k] = v;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Activity.Add(ActivityKind.Warning, "Could not read the stream statistics; starting them again: " + ex.Message);
        }

        return _stats;
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Plugin.Instance!.StateFolder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_stats));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Activity.Add(ActivityKind.Warning, "Could not save the stream statistics: " + ex.Message);
        }
    }

    /// <summary>A stream of the channel has started: count it and mark it as streamed now.</summary>
    public static void Opened(string key)
    {
        lock (Lock)
        {
            var all = Loaded();
            if (!all.TryGetValue(key, out var s))
            {
                s = new ChannelStreamStats();
                all[key] = s;
            }

            s.Count++;
            s.Last = DateTime.UtcNow;
            Save();
        }
    }

    /// <summary>A stream of the channel has stopped: it was last streamed now.</summary>
    public static void Closed(string key)
    {
        lock (Lock)
        {
            if (Loaded().TryGetValue(key, out var s))
            {
                s.Last = DateTime.UtcNow;
                Save();
            }
        }
    }

    /// <summary>A copy of every channel's statistics.</summary>
    public static Dictionary<string, ChannelStreamStats> All()
    {
        lock (Lock)
        {
            return Loaded().ToDictionary(
                k => k.Key,
                v => new ChannelStreamStats { Count = v.Value.Count, Last = v.Value.Last },
                StringComparer.OrdinalIgnoreCase);
        }
    }
}
