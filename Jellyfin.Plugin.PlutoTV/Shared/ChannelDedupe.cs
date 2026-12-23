// ChannelDedupe.cs - shared duplicate-channel check for tescophil's Jellyfin Live TV plugins (BBC, Pluto TV, Plex TV).
//
// Self-contained: it needs only the BCL, Jellyfin.Controller and Microsoft.Extensions.Logging, so the same file can be
// copied unchanged into each plugin. Each plugin compiles its own copy into its own assembly, so the identical type
// names never clash.
//
// How it works
// - Every plugin has a priority list (default "BBC", "Pluto", "Plex", highest first). A plugin's own place in it is
//   found from its name.
// - The other copies of a channel are read from the channels Jellyfin's Live TV already has from the other tuners
//   (any tuner type: M3U, HDHomeRun...). The plugin never changes those tuners or their channels.
// - Plugins with this check share all their channels, also the ones they left out as duplicates (see Publish), and those
//   are read instead of Jellyfin's list. Jellyfin's list only has what was left after the last check, so after a change of
//   priority the channels the other plugin is about to bring back would be missing from it and end up listed twice.
// - Two plugins that each put the other one higher would both leave a channel out. Each shares its priority list, and
//   when the lists disagree like that neither gives way: listed twice, with a note, rather than lost.
// - A plugin only leaves a channel out of its own playlist and guide when a HIGHER-priority source has a WORKING copy
//   of it. Lower-priority sources never make a plugin skip anything, so the plugins can't skip each other's copies.
// - "Working" comes from the other plugin's own stream checks when it publishes them (see Publish: a small JSON file
//   per plugin in Jellyfin's data folder, under livetv-dedupe/). For a source that publishes nothing (an older plugin
//   version, an aerial tuner, a plain M3U), the copy's stream is probed directly: its HLS playlist or MPEG-TS stream
//   has to deliver real media.
// - Channels match by cleaned-up name (case, spaces, punctuation and suffixes such as HD/UK ignored; "loose" matching also
//   ignores filler words such as "TV" and "Channel") or by guide id (tvg-id / call sign).
// - The same name is always a duplicate: services often run the same channel to a different timetable, so a different
//   schedule proves nothing. A similar name ("The Wicked Tuna Channel" and "Wicked Tuna") is a duplicate only when the
//   guides show mostly the same programmes, whatever time each is on. The other copy's guide is read from the XMLTV guides set up in Live TV, so it
//   works for any tuner.
// - Always-keep and always-skip lists override the check for single channels.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Shared.LiveTvDedupe;

/// <summary>The duplicate-check settings of one plugin.</summary>
public sealed class DedupeSettings
{
    /// <summary>The built-in priority list, highest first.</summary>
    public const string DefaultPriority = "BBC\nPluto\nPlex";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Sources, highest priority first, one per line. Each line is matched (ignoring case) against a tuner's name and
    /// address in Jellyfin's Live TV settings. A line "*" stands for every tuner not named on another line; without
    /// one, unlisted tuners count as higher priority than everything listed (their channels are kept, never ours).
    /// </summary>
    public string Priority { get; set; } = DefaultPriority;

    /// <summary>
    /// On: skip only when the higher-priority copy works (its plugin's own checks, or a probe of its stream).
    /// Off: skip whenever a higher-priority source has the channel at all.
    /// </summary>
    public bool RequireWorkingCopy { get; set; } = true;

    /// <summary>Loose matching: also ignore filler words ("TV", "Channel", "The"...) and allow one name to be the start of the other.</summary>
    public bool LooseMatching { get; set; }

    /// <summary>Also match similar names when their guides show the same programmes: see <see cref="ScheduleCompare"/>.</summary>
    public bool CompareSchedules { get; set; } = true;

    /// <summary>Channel names (or keys) never skipped, one per line.</summary>
    public string AlwaysKeep { get; set; } = string.Empty;

    /// <summary>Channel names (or keys) always skipped, one per line.</summary>
    public string AlwaysSkip { get; set; } = string.Empty;
}

/// <summary>One of this plugin's channels, as the duplicate check sees it.</summary>
public sealed class DedupeChannel
{
    /// <summary>The plugin's own stable key for the channel.</summary>
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Guide ids: tvg-id, call sign, slug... Any one matching another copy's guide id is a match.</summary>
    public List<string> GuideIds { get; set; } = new();

    /// <summary>Result of the plugin's own stream check: true works, false fails, null not checked.</summary>
    public bool? Working { get; set; }

    /// <summary>Whether the plugin currently sends the channel to Jellyfin (for the published file only).</summary>
    public bool Published { get; set; } = true;

    /// <summary>
    /// Whether it is only missing from Jellyfin because the last duplicate check left it out (for the published file
    /// only): it comes back by itself when the priority changes. False for a channel hidden or always skipped.
    /// </summary>
    public bool LeftOut { get; set; }
}

/// <summary>One programme of a channel's guide, as the schedule comparison sees it.</summary>
public sealed class DedupeProgramme
{
    public DateTimeOffset Start { get; set; }

    public DateTimeOffset Stop { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>The episode's title, if any.</summary>
    public string? SubTitle { get; set; }

    public int? Season { get; set; }

    public int? Episode { get; set; }
}

/// <summary>A channel left out, and why.</summary>
public sealed class DedupeSkip
{
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>"name", "guide id", "always-skip list".</summary>
    public string MatchedBy { get; set; } = string.Empty;

    /// <summary>What <see cref="MatchedBy"/> says for a channel on the always-skip list.</summary>
    internal const string AlwaysSkipList = "always-skip list";

    public string? OtherName { get; set; }

    public string? OtherSource { get; set; }

    /// <summary>How the other copy was found to work: "its plugin's check", "stream probe", "not checked".</summary>
    public string? OtherCheckedBy { get; set; }

    /// <summary>One plain sentence for the settings page.</summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>A channel that matched a higher-priority copy but was kept: that copy did not work, or only its name is similar.</summary>
public sealed class DedupeKept
{
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;
}

public sealed class DedupeResult
{
    public List<DedupeSkip> Skipped { get; set; } = new();

    public List<DedupeKept> Kept { get; set; } = new();

    /// <summary>Other sources seen, with their rank relative to this plugin: "BBC iPlayer (higher, 54 channels)".</summary>
    public List<string> Sources { get; set; } = new();

    /// <summary>Problems worth showing (a tuner's channels could not be read...).</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>How many of one channel's programmes the other shows too, whatever time they are on.</summary>
public static class ScheduleCompare
{
    /// <summary>From this percentage, channels with similar names are the same channel.</summary>
    public const int ClearlySame = 70;

    /// <summary>How far back and ahead of now programmes are compared.</summary>
    internal static readonly TimeSpan Back = TimeSpan.FromHours(6);

    internal static readonly TimeSpan Ahead = TimeSpan.FromHours(24);

    private static readonly Regex JustANumber = new("^(episode|ep|part)[0-9]+$", RegexOptions.CultureInvariant);

    private enum Verdict
    {
        Unknown,
        Different,
        Same
    }

    /// <summary>
    /// The share of our programmes, 0 to 100 by running time, that the other channel also shows at some point in its
    /// guide. The same channel often runs to a different timetable on another service, so times don't matter. Null when
    /// there is too little to compare: fewer than 4 programmes or 3 hours that say anything either way. On a channel that
    /// shows one series all day the titles alone say nothing, so the episode has to match.
    /// </summary>
    public static int? Percent(
        IReadOnlyList<DedupeProgramme> ours, IReadOnlyList<DedupeProgramme> theirs, string ourName, string theirName, DateTimeOffset now)
    {
        if (ours.Count == 0 || theirs.Count == 0)
        {
            return null;
        }

        var from = new[] { now - Back, ours.Min(p => p.Start), theirs.Min(p => p.Start) }.Max();
        var to = new[] { now + Ahead, ours.Max(p => p.Stop), theirs.Max(p => p.Stop) }.Min();
        var names = new HashSet<string>(StringComparer.Ordinal) { Key(ourName), Key(theirName), LooseKey(ourName), LooseKey(theirName) };
        var inRange = theirs.Where(p => p.Stop > now - Back && p.Start < now + Ahead).ToList();
        double same = 0, compared = 0;
        var count = 0;
        foreach (var p in ours)
        {
            var start = p.Start > from ? p.Start : from;
            var stop = p.Stop < to ? p.Stop : to;
            if (stop <= start)
            {
                continue;
            }

            var verdict = Verdict.Unknown;
            var unclear = false;
            foreach (var q in inRange)
            {
                var v = Compare(p, q, names);
                if (v == Verdict.Same)
                {
                    verdict = v;
                    break;
                }

                // The same show with nothing to tell the episode by: neither for nor against.
                unclear |= v == Verdict.Unknown;
                verdict = Verdict.Different;
            }

            if (verdict == Verdict.Unknown || (verdict == Verdict.Different && unclear))
            {
                continue;
            }

            var minutes = (stop - start).TotalMinutes;
            compared += minutes;
            same += verdict == Verdict.Same ? minutes : 0;
            count++;
        }

        return count >= 4 && compared >= 180 ? (int)Math.Round(100 * same / compared) : null;
    }

    private static Verdict Compare(DedupeProgramme p, DedupeProgramme q, HashSet<string> channelNames)
    {
        string a = Key(p.Title), b = Key(q.Title), ea = Key(p.SubTitle), eb = Key(q.SubTitle);
        if (a.Length == 0 || b.Length == 0)
        {
            return Verdict.Unknown;
        }

        // One guide may give the episode where the other gives the show, or "Show: Episode" as one title.
        if (!Alike(a, b))
        {
            return (ea.Length > 0 && ea == b) || (eb.Length > 0 && eb == a) ? Verdict.Same : Verdict.Different;
        }

        // An episode title that only repeats the show says nothing, and "Episode 5" on both says little without the series.
        var episodes = ea.Length > 0 && eb.Length > 0 && ea != a && eb != b;
        var numbers = p.Season > 0 && q.Season > 0 && p.Episode > 0 && q.Episode > 0;
        if (episodes && ea == eb && JustANumber.IsMatch(ea))
        {
            return !numbers ? Verdict.Unknown : p.Season == q.Season && p.Episode == q.Episode ? Verdict.Same : Verdict.Different;
        }

        if ((episodes && Alike(ea, eb)) || (numbers && p.Season == q.Season && p.Episode == q.Episode))
        {
            return Verdict.Same;
        }

        if (episodes || numbers)
        {
            return Verdict.Different;
        }

        // No episodes to compare: the same show, unless it is just the channel's name.
        return !channelNames.Contains(a) && !channelNames.Contains(b) ? Verdict.Same : Verdict.Unknown;
    }

    /// <summary>The same, or one starts with the other ("Haunted: The Mill" and "Haunted"), but not "Part 1" and "Part 10".</summary>
    private static bool Alike(string a, string b)
    {
        if (a == b)
        {
            return true;
        }

        var (small, large) = a.Length < b.Length ? (a, b) : (b, a);
        return small.Length >= 5 && large.StartsWith(small, StringComparison.Ordinal)
               && !(char.IsDigit(large[small.Length]) && char.IsDigit(small[^1]));
    }

    /// <summary>A title's letters and digits only, in lower case and without accents.</summary>
    private static string Key(string? text) => string.Concat((text ?? string.Empty)
        .Replace("&", "and", StringComparison.Ordinal).Normalize(NormalizationForm.FormD).ToLowerInvariant().Where(char.IsLetterOrDigit));

    private static string LooseKey(string text) => ChannelDedupe.Compact(ChannelDedupe.Clean(text, true));
}

/// <summary>The duplicate check. One instance per plugin; thread-safe.</summary>
public sealed class ChannelDedupe
{
    private const string BoardFolder = "livetv-dedupe";
    private static readonly TimeSpan BoardFreshFor = TimeSpan.FromDays(3);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _boardLock = new();
    private readonly string _selfName;
    private readonly IConfigurationManager _config;
    private readonly IApplicationPaths _paths;
    private readonly IServiceProvider _services;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger _logger;

    /// <param name="selfName">This plugin's name as it appears in the priority list, e.g. "Plex".</param>
    public ChannelDedupe(
        string selfName,
        IConfigurationManager config,
        IApplicationPaths paths,
        IServiceProvider services,
        IHttpClientFactory httpFactory,
        ILogger logger)
    {
        _selfName = selfName;
        _config = config;
        _paths = paths;
        _services = services;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    // ------------------------------------------------------------------ published check results

    private sealed class Board
    {
        public string Source { get; set; } = string.Empty;

        public string? TunerId { get; set; }

        public DateTimeOffset Updated { get; set; }

        /// <summary>The plugin's priority list. Null: a version that doesn't share it, nor what it left out.</summary>
        public string? Priority { get; set; }

        /// <summary>Whether the plugin's duplicate check is on.</summary>
        public bool CheckOn { get; set; } = true;

        public List<DedupeChannel> Channels { get; set; } = new();
    }

    private string BoardDir => Path.Combine(_paths.DataPath, BoardFolder);

    private static string FileNameOf(string source) =>
        Regex.Replace(source.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-') + ".json";

    /// <summary>Marks the channels a check left out, ready for <see cref="Publish"/>.</summary>
    public static void Mark(IEnumerable<DedupeChannel> channels, IEnumerable<DedupeSkip> skipped)
    {
        var byKey = skipped.GroupBy(s => s.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            if (byKey.TryGetValue(channel.Key, out var skip))
            {
                channel.LeftOut = channel.Published && skip.MatchedBy != DedupeSkip.AlwaysSkipList;
                channel.Published = false;
            }
        }
    }

    /// <summary>
    /// Publishes this plugin's channels, their check results and its priority list for the other plugins' duplicate
    /// checks. Call it after each check, with the channels it left out marked (see <see cref="Mark"/>).
    /// </summary>
    public void Publish(IEnumerable<DedupeChannel> channels, string? ownTunerId, DedupeSettings settings)
    {
        lock (_boardLock)
        {
            WriteBoard(new Board
            {
                Source = _selfName,
                TunerId = ownTunerId,
                Updated = DateTimeOffset.UtcNow,
                Priority = string.Join('\n', PriorityLines(settings.Priority)),
                CheckOn = settings.Enabled,
                Channels = channels.ToList()
            });
        }
    }

    /// <summary>
    /// Shares changed settings straight away, without a check, so the other plugins know which channels this one is
    /// about to bring back or leave out. Call it when the plugin's settings are saved.
    /// </summary>
    public void PublishSettings(DedupeSettings settings)
    {
        lock (_boardLock)
        {
            try
            {
                var path = Path.Combine(BoardDir, FileNameOf(_selfName));
                var priority = string.Join('\n', PriorityLines(settings.Priority));
                var board = File.Exists(path) ? JsonSerializer.Deserialize<Board>(File.ReadAllText(path)) : null;

                // A file without a priority was written by an older version, which didn't say what it left out.
                if (board?.Priority != null && (board.Priority != priority || board.CheckOn != settings.Enabled))
                {
                    board.Priority = priority;
                    board.CheckOn = settings.Enabled;
                    WriteBoard(board);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not share the duplicate check's settings");
            }
        }
    }

    private void WriteBoard(Board board)
    {
        try
        {
            Directory.CreateDirectory(BoardDir);
            var path = Path.Combine(BoardDir, FileNameOf(_selfName));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(board, Json));
            File.Move(tmp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not publish channel check results for the duplicate check");
        }
    }

    private List<Board> ReadBoards()
    {
        var list = new List<Board>();
        try
        {
            if (!Directory.Exists(BoardDir))
            {
                return list;
            }

            foreach (var file in Directory.EnumerateFiles(BoardDir, "*.json"))
            {
                try
                {
                    var board = JsonSerializer.Deserialize<Board>(File.ReadAllText(file));
                    if (board != null && !string.Equals(board.Source, _selfName, StringComparison.OrdinalIgnoreCase)
                        && DateTimeOffset.UtcNow - board.Updated < BoardFreshFor)
                    {
                        list.Add(board);
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Unreadable duplicate-check file {File}", file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not list duplicate-check files");
        }

        return list;
    }

    // ------------------------------------------------------------------ priority

    private static List<string> PriorityLines(string? text) =>
        (string.IsNullOrWhiteSpace(text) ? DedupeSettings.DefaultPriority : text)
        .Split(new[] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();

    /// <summary>Position in the priority list (0 = highest); unlisted names take the "*" line, or -1 (above all) without one.</summary>
    internal static int Rank(List<string> lines, string description)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i] != "*" && description.Contains(lines[i], StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        var star = lines.IndexOf("*");
        return star >= 0 ? star : -1;
    }

    // ------------------------------------------------------------------ the check

    private sealed class Copy
    {
        public string Source { get; init; } = string.Empty;

        public string? TunerId { get; init; }

        public int Rank { get; init; }

        public string Name { get; init; } = string.Empty;

        public List<string> GuideIds { get; init; } = new();

        public string? StreamUrl { get; init; }

        public bool? Working { get; set; }
    }

    /// <summary>A possible duplicate. Sure: the name (or guide id) is enough. Not sure: the programmes have to match.</summary>
    private sealed record Candidate(Copy Copy, string By, bool Sure);

    /// <summary>
    /// Works out which of <paramref name="mine"/> to leave out. Reads the channels Jellyfin's Live TV has from every
    /// tuner except <paramref name="ownTunerId"/>; changes nothing anywhere.
    /// </summary>
    /// <param name="mine">This plugin's channels.</param>
    /// <param name="settings">The duplicate-check settings.</param>
    /// <param name="ownTunerId">The id of this plugin's own tuner in Live TV.</param>
    /// <param name="ownSchedule">
    /// Gets one of this plugin's channels' real programmes for about the next day (no placeholders). Only called for
    /// channels with a possible match. Null: names alone decide.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<DedupeResult> FindSkipsAsync(
        IReadOnlyList<DedupeChannel> mine,
        DedupeSettings settings,
        string? ownTunerId,
        Func<DedupeChannel, CancellationToken, Task<IReadOnlyList<DedupeProgramme>>>? ownSchedule,
        CancellationToken ct)
    {
        var result = new DedupeResult();
        var lines = PriorityLines(settings.Priority);
        var selfRank = Rank(lines, _selfName);
        var keep = NameList(settings.AlwaysKeep, settings.LooseMatching);
        var skip = NameList(settings.AlwaysSkip, settings.LooseMatching);

        var copies = await ReadOtherCopiesAsync(lines, ownTunerId, result, ct).ConfigureAwait(false);
        foreach (var g in copies.GroupBy(c => c.Source))
        {
            var rank = g.First().Rank;
            var where = rank < selfRank ? "higher priority" : rank == selfRank ? "same priority" : "lower priority";
            result.Sources.Add($"{g.Key} ({where}, {g.Count()} channels)");
        }

        // Only higher-priority sources can make this plugin skip a channel.
        var higher = copies.Where(c => c.Rank < selfRank).ToList();
        var byName = higher.GroupBy(c => Clean(c.Name, settings.LooseMatching)).Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.ToList());
        // The same names without spaces, so "Haunt TV" finds "HauntTV". Every word still has to be there.
        var byCompactName = byName.GroupBy(kv => Compact(kv.Key))
            .ToDictionary(g => g.Key, g => g.SelectMany(kv => kv.Value).ToList());
        var byGuide = higher.SelectMany(c => c.GuideIds.Select(id => (Id: CleanId(id), Copy: c)))
            .Where(x => x.Id.Length >= 3)
            .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Select(x => x.Copy).Distinct().ToList());
        var probes = new ConcurrentDictionary<string, Task<bool>>(StringComparer.Ordinal);
        var compare = settings.CompareSchedules && ownSchedule != null;
        var similarNames = compare ? higher.Select(c => (Name: new NameWords(c.Name), Copy: c)).ToList() : new();
        var candidates = new List<(DedupeChannel Channel, List<Candidate> Matches)>();

        foreach (var ch in mine)
        {
            ct.ThrowIfCancellationRequested();
            var clean = Clean(ch.Name, settings.LooseMatching);
            if (keep.Contains(Compact(clean)) || keep.Contains(ch.Key.ToLowerInvariant()))
            {
                continue;
            }

            if (skip.Contains(Compact(clean)) || skip.Contains(ch.Key.ToLowerInvariant()))
            {
                result.Skipped.Add(new DedupeSkip
                {
                    Key = ch.Key, Name = ch.Name, MatchedBy = DedupeSkip.AlwaysSkipList, Reason = "On the always-skip list."
                });
                continue;
            }

            var matches = new List<Candidate>();
            foreach (var c in byCompactName.TryGetValue(Compact(clean), out var named) ? named : new List<Copy>())
            {
                matches.Add(new Candidate(c, "name", true));
            }

            if (settings.LooseMatching && clean.Contains(' ', StringComparison.Ordinal))
            {
                // Loose: one name may be the start of the other ("Dave" vs "Dave ja vu" is not, "Crime 360" vs "Crime 360 Plus" is).
                foreach (var (name, list) in byName)
                {
                    if (name != clean && name.Contains(' ', StringComparison.Ordinal)
                        && (name.StartsWith(clean + " ", StringComparison.Ordinal) || clean.StartsWith(name + " ", StringComparison.Ordinal)))
                    {
                        matches.AddRange(list.Select(c => new Candidate(c, "similar name", true)));
                    }
                }
            }

            foreach (var id in ch.GuideIds.Select(CleanId).Where(id => id.Length >= 3).Distinct())
            {
                if (byGuide.TryGetValue(id, out var list))
                {
                    matches.AddRange(list.Where(c => !matches.Any(m => ReferenceEquals(m.Copy, c))).Select(c => new Candidate(c, "guide id", true)));
                }
            }

            if (compare)
            {
                // Similar names count only when the schedules prove it.
                var own = new NameWords(ch.Name);
                matches.AddRange(similarNames
                    .Where(x => own.IsSimilarTo(x.Name) && !matches.Any(m => ReferenceEquals(m.Copy, x.Copy)))
                    .Select(x => new Candidate(x.Copy, "similar name", false)));
            }

            if (matches.Count > 0)
            {
                candidates.Add((ch, matches));
            }
        }

        var schedules = compare && candidates.Count > 0
            ? await ReadSchedulesAsync(candidates.SelectMany(c => c.Matches).Where(m => !m.Sure).Select(m => m.Copy).Distinct().ToList(), result, ct).ConfigureAwait(false)
            : new Dictionary<Copy, List<DedupeProgramme>>();

        foreach (var (ch, matches) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<DedupeProgramme>? own = null;
            DedupeSkip? decision = null;
            var broken = new List<string>();
            var different = new List<string>();
            foreach (var (copy, by, sure) in matches.OrderBy(m => m.Sure ? 0 : 1).ThenBy(m => m.Copy.Rank).ThenBy(m => m.By == "name" ? 0 : 1))
            {
                var schedule = string.Empty;
                if (!sure)
                {
                    if (!schedules.TryGetValue(copy, out var theirs))
                    {
                        continue;
                    }

                    own ??= await OwnScheduleAsync(ch, ownSchedule!, ct).ConfigureAwait(false);
                    var match = ScheduleCompare.Percent(own, theirs, ch.Name, copy.Name, DateTimeOffset.UtcNow);
                    if (match is null || match < ScheduleCompare.ClearlySame)
                    {
                        // Names that are nothing alike in the guide aren't worth listing, unless only filler words differ.
                        if (match != null && (match >= 30 || new NameWords(ch.Name).SameButFiller(new NameWords(copy.Name))))
                        {
                            different.Add($"\"{copy.Name}\" on {copy.Source} has a similar name, but only {match}% of the programmes match");
                        }

                        continue;
                    }

                    schedule = $"; {match}% of the programmes match";
                }

                string checkedBy;
                bool works;
                if (!settings.RequireWorkingCopy)
                {
                    works = true;
                    checkedBy = "not checked";
                }
                else if (copy.Working is bool known)
                {
                    works = known;
                    checkedBy = "its plugin's check";
                }
                else if (!string.IsNullOrEmpty(copy.StreamUrl))
                {
                    works = await probes.GetOrAdd(copy.StreamUrl, u => ProbeAsync(u, ct)).ConfigureAwait(false);
                    checkedBy = "stream probe";
                }
                else
                {
                    works = false;
                    checkedBy = "no stream address to check";
                }

                if (works)
                {
                    decision = new DedupeSkip
                    {
                        Key = ch.Key,
                        Name = ch.Name,
                        MatchedBy = by,
                        OtherName = copy.Name,
                        OtherSource = copy.Source,
                        OtherCheckedBy = checkedBy,
                        Reason = $"\"{copy.Name}\" on {copy.Source} (matched by {by}{schedule}"
                                 + (settings.RequireWorkingCopy ? $"; works, by {checkedBy})" : ")")
                    };
                    break;
                }

                broken.Add($"\"{copy.Name}\" on {copy.Source}");
            }

            if (decision != null)
            {
                result.Skipped.Add(decision);
            }
            else if (broken.Count + different.Count > 0)
            {
                if (broken.Count > 0)
                {
                    different.Insert(0, string.Join(", ", broken) + (broken.Count == 1 ? " doesn't" : " don't") + " work right now");
                }

                result.Kept.Add(new DedupeKept { Key = ch.Key, Name = ch.Name, Reason = "Kept: " + string.Join("; ", different) + "." });
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<DedupeProgramme>> OwnScheduleAsync(
        DedupeChannel channel, Func<DedupeChannel, CancellationToken, Task<IReadOnlyList<DedupeProgramme>>> ownSchedule, CancellationToken ct)
    {
        try
        {
            return await ownSchedule(channel, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Duplicate check: no schedule for {Channel}", channel.Name);
            return Array.Empty<DedupeProgramme>();
        }
    }

    /// <summary>
    /// Every channel of every other tuner in Jellyfin's Live TV, with its source name, rank and published check result.
    /// For a plugin that shares its channels, the ones it has, including those it left out as duplicates.
    /// </summary>
    private async Task<List<Copy>> ReadOtherCopiesAsync(List<string> lines, string? ownTunerId, DedupeResult result, CancellationToken ct)
    {
        var options = _config.GetConfiguration<LiveTvOptions>("livetv");
        var tuners = (options.TunerHosts ?? Array.Empty<TunerHostInfo>())
            .Where(t => !string.Equals(t.Id, ownTunerId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(t => t.Id ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        var copies = new List<Copy>();
        if (tuners.Count == 0)
        {
            return copies;
        }

        var hosts = _services.GetService(typeof(IEnumerable<ITunerHost>)) as IEnumerable<ITunerHost> ?? Array.Empty<ITunerHost>();
        var channels = new List<ChannelInfo>();
        foreach (var host in hosts)
        {
            if (!tuners.Values.Any(t => string.Equals(t.Type, host.Type, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                // The cached lists Jellyfin made at its last guide refresh, so other plugins' playlists aren't re-read.
                channels.AddRange(await host.GetChannels(true, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read the {Type} tuners' channels for the duplicate check", host.Type);
                result.Notes.Add($"Could not read the {host.Name} channels: {ex.Message}");
            }
        }

        var boards = ReadBoards();
        var self = (options.TunerHosts ?? Array.Empty<TunerHostInfo>())
            .FirstOrDefault(t => string.Equals(t.Id, ownTunerId, StringComparison.OrdinalIgnoreCase));
        var selfDescription = _selfName + " " + self?.FriendlyName + " " + self?.Url;
        var selfRank = Rank(lines, _selfName);
        var listed = channels.Where(c => !string.IsNullOrEmpty(c.TunerHostId)).ToLookup(c => c.TunerHostId, StringComparer.OrdinalIgnoreCase);
        foreach (var tuner in tuners.Values)
        {
            var source = string.IsNullOrWhiteSpace(tuner.FriendlyName) ? tuner.Type + " tuner" : tuner.FriendlyName;
            var description = source + " " + tuner.Url;
            var rank = Rank(lines, description);
            Copy CopyOf(string? name, List<string> ids, string? url, bool? working) => new()
            {
                Source = source, TunerId = tuner.Id, Rank = rank, Name = name ?? string.Empty, GuideIds = ids, StreamUrl = url, Working = working
            };

            // What that plugin says about its own channels, when it says anything for this tuner.
            var board = boards.FirstOrDefault(b => string.Equals(b.TunerId, tuner.Id, StringComparison.OrdinalIgnoreCase))
                        ?? boards.FirstOrDefault(b => b.TunerId == null && description.Contains(b.Source, StringComparison.OrdinalIgnoreCase));
            var inJellyfin = listed[tuner.Id ?? string.Empty].ToList();
            if (board?.Priority == null)
            {
                foreach (var ci in inJellyfin)
                {
                    var ids = IdsOf(ci);
                    var name = Clean(ci.Name, false);
                    var entry = board?.Channels.FirstOrDefault(c => Clean(c.Name, false) == name)
                                ?? board?.Channels.FirstOrDefault(c => c.GuideIds.Select(CleanId).Intersect(ids.Select(CleanId)).Any(i => i.Length >= 3));
                    copies.Add(CopyOf(ci.Name, ids, ci.Path, entry?.Working));
                }

                continue;
            }

            // Its own list says we go first while ours says it does: if both gave way the channel would be on neither.
            var theirLines = PriorityLines(board.Priority);
            if (rank < selfRank && board.CheckOn && Rank(theirLines, selfDescription) < Rank(theirLines, board.Source))
            {
                result.Notes.Add($"{source} puts {_selfName} above itself in its own priority list, so nothing is left out for it. Set the same order in both plugins");
                continue;
            }

            var byId = inJellyfin.SelectMany(c => IdsOf(c).Select(id => (Id: id, Channel: c)))
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Channel, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in board.Channels.Where(c => c.Published || c.LeftOut))
            {
                var ci = entry.GuideIds.Select(id => byId.GetValueOrDefault(id)).FirstOrDefault(c => c != null);
                copies.Add(CopyOf(entry.Name, ci == null ? entry.GuideIds : IdsOf(ci), ci?.Path, entry.Working));
            }
        }

        return copies;
    }

    private static List<string> IdsOf(ChannelInfo channel) =>
        new[] { channel.TunerChannelId, channel.CallSign }.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();

    // ------------------------------------------------------------------ the other copies' guides

    private static readonly string[] OwnGuides = { "/BbcLiveTv/guide.xml", "/PlutoTV/guide.xml", "/PlexTV/guide.xml" };

    /// <summary>
    /// Programmes for the given channels, from the XMLTV guides in Live TV. These plugins' own guides are asked for
    /// directly, as they answer from their saved copy; any other guide is read from the copy Jellyfin last downloaded.
    /// </summary>
    private async Task<Dictionary<Copy, List<DedupeProgramme>>> ReadSchedulesAsync(List<Copy> copies, DedupeResult result, CancellationToken ct)
    {
        var found = new Dictionary<Copy, List<DedupeProgramme>>();
        var providers = (_config.GetConfiguration<LiveTvOptions>("livetv").ListingProviders ?? Array.Empty<ListingsProviderInfo>())
            .Where(p => string.Equals(p.Type, "xmltv", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.Path));
        foreach (var provider in providers)
        {
            var wanted = copies.Where(c => !found.ContainsKey(c) && (provider.EnableAllTuners
                || (provider.EnabledTuners ?? Array.Empty<string>()).Contains(c.TunerId, StringComparer.OrdinalIgnoreCase))).ToList();
            if (wanted.Count == 0)
            {
                continue;
            }

            try
            {
                foreach (var (copy, programmes) in await ReadProviderAsync(provider, wanted, ct).ConfigureAwait(false))
                {
                    found[copy] = programmes;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && ex is HttpRequestException or IOException or UnauthorizedAccessException or XmlException
                                           or UriFormatException or OperationCanceledException or InvalidOperationException)
            {
                _logger.LogWarning("Duplicate check: could not read the guide {Guide}: {Error}", Redact(provider.Path), ex.Message);
                result.Notes.Add($"Could not read a guide to compare schedules: {ex.Message}");
            }
        }

        return found;
    }

    private async Task<Dictionary<Copy, List<DedupeProgramme>>> ReadProviderAsync(ListingsProviderInfo provider, List<Copy> wanted, CancellationToken ct)
    {
        var saved = Path.Join(_paths.CachePath, "xmltv", provider.Id + ".xml");
        if (OwnGuides.Any(g => provider.Path.Contains(g, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromMinutes(2));
                var http = _httpFactory.CreateClient();
                using var resp = await http.GetAsync(new Uri(provider.Path), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                await using var live = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                return await ReadXmltvAsync(live, wanted, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && File.Exists(saved)
                                       && ex is HttpRequestException or IOException or XmlException or OperationCanceledException)
            {
                _logger.LogDebug(ex, "Duplicate check: using Jellyfin's saved copy of {Guide}", Redact(provider.Path));
            }
        }

        var file = File.Exists(saved) ? saved
            : !provider.Path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
              && provider.Path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) && File.Exists(provider.Path) ? provider.Path : null;
        if (file == null)
        {
            return new Dictionary<Copy, List<DedupeProgramme>>();
        }

        await using var stream = File.OpenRead(file);
        return await ReadXmltvAsync(stream, wanted, ct).ConfigureAwait(false);
    }

    /// <summary>Reads the wanted channels' programmes from an XMLTV guide, one element at a time so a big guide needs little memory.</summary>
    private static async Task<Dictionary<Copy, List<DedupeProgramme>>> ReadXmltvAsync(Stream stream, List<Copy> wanted, CancellationToken ct)
    {
        var byId = new Dictionary<string, List<Copy>>(StringComparer.OrdinalIgnoreCase);
        foreach (var copy in wanted)
        {
            foreach (var id in copy.GuideIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                (byId.TryGetValue(id, out var list) ? list : byId[id] = new List<Copy>()).Add(copy);
            }
        }

        var found = new Dictionary<Copy, List<DedupeProgramme>>();
        var from = DateTimeOffset.UtcNow - ScheduleCompare.Back;
        var to = DateTimeOffset.UtcNow + ScheduleCompare.Ahead;
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        await reader.MoveToContentAsync().ConfigureAwait(false);
        await reader.ReadAsync().ConfigureAwait(false);
        while (!reader.EOF)
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element)
            {
                await reader.ReadAsync().ConfigureAwait(false);
                continue;
            }

            if (reader.Name != "programme" || !byId.TryGetValue(reader.GetAttribute("channel") ?? string.Empty, out var copies)
                || ParseTime(reader.GetAttribute("start")) is not { } start || ParseTime(reader.GetAttribute("stop")) is not { } stop
                || stop <= from || start >= to)
            {
                await reader.SkipAsync().ConfigureAwait(false);
                continue;
            }

            var x = (XElement)await XNode.ReadFromAsync(reader, ct).ConfigureAwait(false);
            var p = new DedupeProgramme { Start = start, Stop = stop, Title = x.Element("title")?.Value ?? string.Empty, SubTitle = x.Element("sub-title")?.Value };
            var number = x.Elements("episode-num").FirstOrDefault(e => (string?)e.Attribute("system") == "xmltv_ns")?.Value.Split('.');
            if (number is { Length: >= 2 }
                && int.TryParse(number[0].Split('/')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var season)
                && int.TryParse(number[1].Split('/')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var episode))
            {
                p.Season = season + 1;
                p.Episode = episode + 1;
            }

            foreach (var copy in copies)
            {
                (found.TryGetValue(copy, out var list) ? list : found[copy] = new List<DedupeProgramme>()).Add(p);
            }
        }

        return found;
    }

    /// <summary>An XMLTV time: "20261222034100 +0000". No offset means UTC.</summary>
    private static DateTimeOffset? ParseTime(string? text)
    {
        var m = Regex.Match(text ?? string.Empty, @"^\s*(\d{12})(\d\d)?\s*([+-])?(\d\d)?:?(\d\d)?");
        if (!m.Success || !DateTime.TryParseExact(
                (m.Groups[1].Value + m.Groups[2].Value).PadRight(14, '0'), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return null;
        }

        var offset = TimeSpan.Zero;
        if (m.Groups[3].Success && m.Groups[4].Success)
        {
            offset = new TimeSpan(
                int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
                m.Groups[5].Success ? int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture) : 0,
                0);
            offset = m.Groups[3].Value == "-" ? -offset : offset;
        }

        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Utc) - offset, TimeSpan.Zero);
    }

    // ------------------------------------------------------------------ matching

    /// <summary>A name's words, for finding channels whose names are close enough to be worth comparing schedules.</summary>
    internal sealed class NameWords
    {
        /// <summary>
        /// Words that make a different version of a channel: regions and languages. Their schedules can be nearly the same
        /// (BBC One and BBC One Wales), so they are never matched on schedule. Neither are names that differ by a number.
        /// </summary>
        private static readonly HashSet<string> Versions = new(StringComparer.Ordinal)
        {
            "scotland", "wales", "cymru", "northern", "ireland", "ni", "north", "south", "east", "west", "midlands", "london", "yorkshire",
            "alba", "deutsch", "deutschland", "espanol", "espana", "francais", "france", "italiano", "italia", "portuguese", "portugues",
            "brasil", "brazil", "latino", "latina", "latin", "arabic", "english", "polski", "nederlands", "canada", "australia", "africa", "asia", "europe",
            "one", "two", "three", "four", "five"
        };

        private readonly HashSet<string> _all;
        private readonly HashSet<string> _main;
        private readonly string _compact;

        public NameWords(string name)
        {
            _all = Clean(name, false).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var main = Clean(name, true);
            _main = main.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            _compact = Compact(main);
        }

        public bool SameButFiller(NameWords other) => _compact.Length > 0 && _compact == other._compact;

        /// <summary>Only filler words differ, or every main word of one name is in the other.</summary>
        public bool IsSimilarTo(NameWords other)
        {
            var (small, large) = _main.Count <= other._main.Count ? (_main, other._main) : (other._main, _main);
            var close = SameButFiller(other)
                        || (small.Count > 0 && (small.Count > 1 || small.First().Length >= 5) && small.IsSubsetOf(large));
            return close && !_all.Except(other._all).Concat(other._all.Except(_all)).Any(w => Versions.Contains(w) || w.Any(char.IsDigit));
        }
    }

    private static readonly string[] Suffixes = { "hd", "fhd", "uhd", "sd", "4k", "uk", "gb", "us", "usa", "england", "intl", "international" };

    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "the", "tv", "channel", "channels", "network", "television", "on", "by", "presents", "live", "plus"
    };

    /// <summary>
    /// A channel name cleaned for comparing: lower case, accents and punctuation removed, "&amp;" read as "and",
    /// bracketed parts and trailing HD/UK-style suffixes dropped. Loose also drops filler words anywhere.
    /// </summary>
    public static string Clean(string? name, bool loose)
    {
        var s = (name ?? string.Empty).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        s = sb.ToString().ToLowerInvariant().Replace("&", " and ", StringComparison.Ordinal).Replace("+", " plus ", StringComparison.Ordinal);
        s = Regex.Replace(s, @"\([^)]*\)|\[[^\]]*\]", " ");
        var words = Regex.Split(s, "[^a-z0-9]+").Where(w => w.Length > 0).ToList();
        while (words.Count > 1 && Suffixes.Contains(words[^1]))
        {
            words.RemoveAt(words.Count - 1);
        }

        if (loose)
        {
            var kept = words.Where(w => !Filler.Contains(w) && w != "and").ToList();
            if (kept.Count > 0)
            {
                words = kept;
            }
        }

        return string.Join(' ', words);
    }

    /// <summary>A cleaned name without its spaces, for comparing whole names.</summary>
    public static string Compact(string cleanName) => cleanName.Replace(" ", string.Empty, StringComparison.Ordinal);

    /// <summary>A guide id cleaned for comparing: lower case, letters and digits only, a trailing ".uk"-style country part dropped.</summary>
    public static string CleanId(string? id)
    {
        var s = (id ?? string.Empty).Trim().ToLowerInvariant();
        var at = s.IndexOf('@', StringComparison.Ordinal);
        if (at > 0)
        {
            s = s[..at];
        }

        s = Regex.Replace(s, @"\.(uk|gb|us|ca|de|fr|es|it|au)$", string.Empty);
        return Regex.Replace(s, "[^a-z0-9]", string.Empty);
    }

    private static HashSet<string> NameList(string? text, bool loose)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(Compact(Clean(line, loose)));
            set.Add(line.ToLowerInvariant());
        }

        set.Remove(string.Empty);
        return set;
    }

    // ------------------------------------------------------------------ stream probe

    /// <summary>
    /// Whether a stream address delivers media: an HLS playlist whose newest segment is MPEG-TS or fMP4 (AES-128
    /// segments are decrypted first), or a direct MPEG-TS stream. Reads at most a few hundred KB.
    /// </summary>
    public async Task<bool> ProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var http = _httpFactory.CreateClient();
            var (first, firstUri) = await ReadAsync(http, new Uri(url), 512 * 1024, null, cts.Token).ConfigureAwait(false);
            if (first == null)
            {
                return false;
            }

            if (!LooksLikePlaylist(first))
            {
                return IsMedia(first, first.Length);
            }

            var text = Encoding.UTF8.GetString(first);
            var playlistUri = firstUri;
            if (text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                var variant = LowestVariant(text);
                if (variant == null)
                {
                    return false;
                }

                playlistUri = new Uri(firstUri, variant);
                var (media, mediaUri) = await ReadAsync(http, playlistUri, 512 * 1024, null, cts.Token).ConfigureAwait(false);
                if (media == null)
                {
                    return false;
                }

                text = Encoding.UTF8.GetString(media);
                playlistUri = mediaUri;
            }

            var lines = text.Split('\n').Select(l => l.Trim()).ToList();
            var segments = lines.Where(l => l.Length > 0 && l[0] != '#').ToList();
            if (segments.Count == 0)
            {
                return false;
            }

            byte[]? key = null, iv = null;
            var keyLine = lines.LastOrDefault(l => l.StartsWith("#EXT-X-KEY", StringComparison.Ordinal));
            if (keyLine != null && keyLine.Contains("METHOD=AES-128", StringComparison.Ordinal))
            {
                var m = Regex.Match(keyLine, "URI=\"([^\"]+)\"");
                if (!m.Success)
                {
                    return false;
                }

                var (k, _) = await ReadAsync(http, new Uri(playlistUri, m.Groups[1].Value), 64, null, cts.Token).ConfigureAwait(false);
                if (k == null || k.Length != 16)
                {
                    return false;
                }

                key = k;
                var ivm = Regex.Match(keyLine, "IV=0x([0-9A-Fa-f]+)");
                if (ivm.Success)
                {
                    iv = Convert.FromHexString(ivm.Groups[1].Value.PadLeft(32, '0')[^32..]);
                }
                else
                {
                    var seqLine = lines.FirstOrDefault(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal));
                    long.TryParse(seqLine?["#EXT-X-MEDIA-SEQUENCE:".Length..], out var seq);
                    seq += segments.Count - 1;
                    iv = new byte[16];
                    for (var i = 0; i < 8; i++)
                    {
                        iv[15 - i] = (byte)((seq >> (8 * i)) & 0xFF);
                    }
                }
            }
            else if (keyLine != null && !keyLine.Contains("METHOD=NONE", StringComparison.Ordinal))
            {
                // DRM or another method this probe can't read: a segment that downloads counts.
                var (seg, _) = await ReadAsync(http, new Uri(playlistUri, segments[^1]), 65536, 65535, cts.Token).ConfigureAwait(false);
                return seg is { Length: >= 1024 };
            }

            var (data, _) = await ReadAsync(http, new Uri(playlistUri, segments[^1]), 65536, 65535, cts.Token).ConfigureAwait(false);
            if (data == null)
            {
                return false;
            }

            if (key != null)
            {
                var len = data.Length - (data.Length % 16);
                if (len < 32)
                {
                    return false;
                }

                using var aes = Aes.Create();
                aes.Key = key;
                data = aes.DecryptCbc(data.AsSpan(0, len), iv!, PaddingMode.None);
            }

            return IsMedia(data, data.Length);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UriFormatException or OperationCanceledException
                                       or CryptographicException or FormatException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            _logger.LogDebug(ex, "Duplicate check: probing {Url} failed", Redact(url));
            return false;
        }
    }

    private static async Task<(byte[]? Data, Uri FinalUri)> ReadAsync(HttpClient http, Uri uri, int max, long? rangeEnd, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36");
        if (rangeEnd != null)
        {
            req.Headers.Range = new RangeHeaderValue(0, rangeEnd);
        }

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var final = resp.RequestMessage?.RequestUri ?? uri;
        if (!resp.IsSuccessStatusCode)
        {
            return (null, final);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[max];
        var total = 0;
        while (total < max)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return (buffer.AsSpan(0, total).ToArray(), final);
    }

    private static bool LooksLikePlaylist(byte[] data)
    {
        var start = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
        return data.Length >= start + 7 && Encoding.ASCII.GetString(data, start, 7) == "#EXTM3U";
    }

    private static string? LowestVariant(string master)
    {
        var lines = master.Split('\n').Select(l => l.Trim()).ToList();
        string? best = null;
        var bestBw = long.MaxValue;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                continue;
            }

            var m = Regex.Match(lines[i], @"(?<![A-Z-])BANDWIDTH=(\d+)");
            var bw = m.Success && long.TryParse(m.Groups[1].Value, out var b) ? b : long.MaxValue - 1;
            var uri = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && l[0] != '#');
            if (uri != null && (best == null || bw < bestBw))
            {
                best = uri;
                bestBw = bw;
            }
        }

        return best;
    }

    /// <summary>MPEG-TS (sync bytes 188 apart) or fMP4/MP4 boxes.</summary>
    private static bool IsMedia(byte[] b, int length)
    {
        for (var start = 0; start < Math.Min(188, length); start++)
        {
            var ok = true;
            for (var n = 0; n < 5; n++)
            {
                var p = start + (n * 188);
                if (p >= length || b[p] != 0x47)
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                return true;
            }
        }

        if (length >= 8)
        {
            var box = Encoding.ASCII.GetString(b, 4, 4);
            return box is "ftyp" or "styp" or "moof" or "moov" or "sidx" or "emsg";
        }

        return false;
    }

    private static string Redact(string url) => Regex.Replace(url, "(?i)(key|token|jwt|x-plex-token)=[^&]+", "$1=...");
}
