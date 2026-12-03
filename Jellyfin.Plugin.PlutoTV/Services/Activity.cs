namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>What kind of work an activity entry describes; the settings page colours entries by it.</summary>
public enum ActivityKind
{
    Info,
    Setup,
    Refresh,
    Stream,
    Ad,
    Join,
    Silence,
    Warning,
    Error
}

/// <summary>One line of the plugin's activity log.</summary>
public record ActivityEntry(long Id, DateTime Time, ActivityKind Kind, string Channel, string Message);

/// <summary>
/// The last 1000 things the plugin did (streams started and stopped, ad breaks, joins, silence fills, refreshes...),
/// kept in memory for the Log tab of the settings page.
/// </summary>
public static class Activity
{
    public const int Capacity = 1000;

    private static readonly LinkedList<ActivityEntry> Entries = new();
    private static readonly object Lock = new();
    private static long _nextId = 1;

    public static void Add(ActivityKind kind, string message, string? channel = null)
    {
        lock (Lock)
        {
            Entries.AddLast(new ActivityEntry(_nextId++, DateTime.UtcNow, kind, channel ?? string.Empty, message));
            while (Entries.Count > Capacity)
            {
                Entries.RemoveFirst();
            }
        }
    }

    /// <summary>Entries newer than <paramref name="afterId"/>, oldest first.</summary>
    public static List<ActivityEntry> Since(long afterId)
    {
        lock (Lock)
        {
            return Entries.Where(e => e.Id > afterId).ToList();
        }
    }

    public static void Clear()
    {
        lock (Lock)
        {
            Entries.Clear();
        }
    }
}
