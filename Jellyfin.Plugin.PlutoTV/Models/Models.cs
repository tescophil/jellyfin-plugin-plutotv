namespace Jellyfin.Plugin.PlutoTV.Models;

public record RegionSpec(string Code, string? Ip);

public class PlutoProgramme
{
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset Stop { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? SubTitle { get; set; }
    public string? Description { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public string? Icon { get; set; }
    public string? Category { get; set; }
    public string? SubGenre { get; set; }

    /// <summary>Pluto's type for what the programme belongs to: "tv", "film", "live"...</summary>
    public string? SeriesType { get; set; }
}

public class PlutoChannel
{
    /// <summary>Unique across regions: "{plutoId}-{region}".</summary>
    public string Key { get; set; } = string.Empty;
    public string PlutoId { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Number { get; set; }
    public string Group { get; set; } = "Pluto TV";
    public string? Logo { get; set; }

    /// <summary>Pluto hands out "images.pluto.tv/missing.png" (a dead link) for channels without a logo.</summary>
    public bool HasLogo => !string.IsNullOrWhiteSpace(Logo)
                           && !Logo.Contains("/missing.", StringComparison.OrdinalIgnoreCase);

    public string? Summary { get; set; }
    public List<PlutoProgramme> Programmes { get; set; } = new();
}

public class ChannelHealth
{
    public bool Healthy { get; set; } = true;
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? LastChecked { get; set; }
    public DateTimeOffset? LastOk { get; set; }
    public string? LastError { get; set; }

    /// <summary>Result of the most recent check, even when a run's verdicts were not applied.</summary>
    public bool? LastAttemptOk { get; set; }

    public string? LastAttemptError { get; set; }
}

/// <summary>A channel the duplicate check left out, and why.</summary>
public class SkippedChannel
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string MatchedBy { get; set; } = string.Empty;
    public string? OtherName { get; set; }
    public string? OtherSource { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public class RunSummary
{
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public int Channels { get; set; }
    public int Checked { get; set; }
    public int Failed { get; set; }
    public bool HealthResultsApplied { get; set; }
    public string? Note { get; set; }

    /// <summary>What happened when the channel categories were fetched.</summary>
    public string? CategoryNote { get; set; }

    /// <summary>What the duplicate check found: the other sources, and any problem reading them.</summary>
    public List<string> DuplicateNotes { get; set; } = new();

    /// <summary>Channels that matched a higher-priority copy but were kept because that copy did not work.</summary>
    public List<string> DuplicatesKept { get; set; } = new();

    /// <summary>Most common failure reasons in the last check run, with how many channels hit each.</summary>
    public Dictionary<string, int> TopErrors { get; set; } = new();

    /// <summary>Raw playlist/segment details (tokens removed) from a few failing channels, for diagnosis.</summary>
    public List<string> Samples { get; set; } = new();
}

public class PlutoSession
{
    public string Token { get; set; } = string.Empty;
    public string Stitcher { get; set; } = string.Empty;
    public string StitcherParams { get; set; } = string.Empty;

    /// <summary>The country whose channels Pluto serves in this session, such as GB.</summary>
    public string? Country { get; set; }
    public DateTimeOffset Expires { get; set; }
}

public class StoredState
{
    public List<PlutoChannel> Channels { get; set; } = new();
    public Dictionary<string, ChannelHealth> Health { get; set; } = new();
    public DateTimeOffset? LastRefresh { get; set; }
    public RunSummary? LastRun { get; set; }

    /// <summary>Per-channel include (true) / exclude (false) choices made in the settings table.</summary>
    public Dictionary<string, bool> Selections { get; set; } = new();

    /// <summary>Channels the duplicate check leaves out of the playlist and guide, by key.</summary>
    public Dictionary<string, SkippedChannel> Skipped { get; set; } = new();
}
