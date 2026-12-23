// ProgrammeKinds.cs - shared by tescophil's Live TV plugins (BBC, Pluto TV, Plex TV); the same file is copied unchanged
// into each plugin.
//
// Jellyfin sorts guide programmes into Movies, Sports, News and For Kids purely by looking for certain words among a
// programme's categories. The sources can't be passed straight through: Plex has no type for a one-off that isn't a
// film, so matches and craft videos arrive as "movie", and Jellyfin's own word lists count "documentary" as news and
// "family" as for children. This works out what a programme really is from its channel, genres, length and episode
// details, and then gives it the matching word only when it belongs there.

using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Shared.Guide;

/// <summary>What the source says about one programme.</summary>
/// <param name="Title">Its title.</param>
/// <param name="Genres">Every genre or category the source gives it.</param>
/// <param name="Minutes">The length of its slot.</param>
/// <param name="SaysFilm">Whether the source marks it as a film.</param>
/// <param name="IsEpisode">Whether it is an episode of something.</param>
/// <param name="Year">Its release year, if known.</param>
public sealed record ProgrammeFacts(string Title, IReadOnlyList<string> Genres, double Minutes, bool SaysFilm, bool IsEpisode, int? Year = null);

/// <summary>The category words that put a programme in each of Jellyfin's sections.</summary>
/// <param name="Movie">The word for films.</param>
/// <param name="Sports">The word for sport.</param>
/// <param name="News">The word for news.</param>
/// <param name="Kids">The word for children's programmes.</param>
public sealed record SectionWords(string Movie = "Movie", string Sports = "Sports", string News = "News", string Kids = "Kids");

/// <summary>Works out which of Jellyfin's sections each programme on a channel belongs in.</summary>
public static class ProgrammeKinds
{
    /// <summary>No film is shorter than this, wherever it is shown.</summary>
    private const double ShortestFilm = 40;

    /// <summary>The shortest film on a channel that isn't a film channel.</summary>
    private const double ShortestFilmElsewhere = 70;

    /// <summary>No film's slot is longer than this, adverts included. Longer ones are placeholders that run for a day or more.</summary>
    private const double LongestFilm = 300;

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex Sport = new(
        @"\b(sports?|sporting|tennis|football|soccer|futbol|golf|cricket|rugby|boxing|wrestling|darts|snooker|billiards|racing|motorsports?|formula (1|one|e)|f1|nascar|motogp|mma|martial arts|ufc|nfl|nba|nhl|mlb|fifa|uefa|basketball|baseball|volleyball|hockey|lacrosse|athletics|olympics?|surfing|skiing|snowboarding|skateboarding|cycling|equestrian|pickleball|padel|esports)\b",
        Options);

    private static readonly Regex News = new(@"\b(news|newsmagazine|weather|current affairs|politics|euronews|bloomberg|cnn|msnbc|cnbc|al jazeera)\b", Options);

    /// <summary>A catch-all genre that sources also give to talk shows, such as Dr. Phil.</summary>
    private static readonly Regex NewsAndInformation = new(@"\bnews\s*(&|\+|/|and)\s*information\b", Options);

    /// <summary>Channels and groups whose programmes aren't news, whatever their genres say.</summary>
    private static readonly Regex Daytime = new(@"\b(daytime|talk shows?|game shows?|reality)\b", Options);

    private static readonly Regex Kids = new(@"\b(kids?|child|children|childrens|children[’']s|toddlers?|pre-?school|cbbc|cbeebies|nick jr)\b", Options);

    private static readonly Regex Films = new(@"\b(movies?|films?|cinema)\b", Options);

    private static readonly Regex FilmGenre = new(@"^\W*(movies?|films?|feature films?)\W*$", Options);

    private static readonly Regex Story = new(
        @"\b(drama|comedy|comedies|rom-?com|action|adventure|horror|thrillers?|romance|romantic|westerns?|sci-?fi|science fiction|fantasy|crime|mystery|war|musicals?|suspense|family|animation|animated|anime|classics?|biography|history|historical|movies?|films?|cinema)\b",
        Options);

    private static readonly Regex NotStory = new(
        @"\b(talk|reality|food|cooking|how-?to|diy|crafts?|hobby|hobbies|home|house|garden|gardening|travel|lifestyle|games?|game shows?|gaming|fashion|beauty|health|fitness|autos?|automotive|cars|shopping|educational|instructional|music|nature|animals|outdoors|variety)\b",
        Options);

    private static readonly Regex NeverFilm = new(@"\b(stand-?up|concerts?|podcasts?|sports? (event|non-event|talk))\b", Options);

    /// <summary>A channel that runs one show or one maker's videos all day, such as "Mythical 24/7".</summary>
    private static readonly Regex NonStop = new(@"\b24\s?/\s?7\b", Options);

    /// <summary>Titles of clips strung together, which sources call films.</summary>
    private static readonly Regex Clips = new(@"\b(compilations?|throwbacks?)\b", Options);

    private static readonly Regex GrownUp = new(
        @"\b(reality|crime|horror|thrillers?|war|talk|adult|mature|true crime|docu\w*|politics|pawn|auctions?)\b", Options);

    private static readonly Regex Documentary = new(@"\bdocu\w*", Options);

    /// <summary>Words that Jellyfin, or an earlier version of a plugin, reads as one of the sections.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "movie", "movies", "film", "films", "sport", "sports", "news", "news & current affairs", "journalism",
        "current affairs", "kids", "children", "childrens", "children's", "cbbc", "cbeebies"
    };

    /// <summary>The categories to give each programme on a channel, in the same order as the programmes.</summary>
    /// <param name="channel">The channel's name.</param>
    /// <param name="group">The channel's group, such as "Sports" or "Entertainment".</param>
    /// <param name="programmes">Its programmes.</param>
    /// <param name="words">The words to use for the sections.</param>
    /// <param name="trustFilms">Whether the source only calls real films films.</param>
    /// <returns>A list of categories per programme: its genres, then the word for its section, if any.</returns>
    public static IReadOnlyList<IReadOnlyList<string>> Categorise(
        string channel, string? group, IReadOnlyList<ProgrammeFacts> programmes, SectionWords? words = null, bool trustFilms = false)
    {
        words ??= new SectionWords();
        var about = channel + " | " + group;
        var sports = Sport.IsMatch(about);
        var news = !sports && News.IsMatch(about) && !Documentary.IsMatch(about);
        var kids = Kids.IsMatch(about);

        // "Tennis" filed under Movies is a tennis channel, but "Sports Movies" is a film channel.
        var films = Films.IsMatch(channel) || (Films.IsMatch(group ?? string.Empty) && !Sport.IsMatch(channel) && !News.IsMatch(channel));
        var doubtful = !films && !trustFilms && FilmsLookWrong(programmes);

        var result = new List<IReadOnlyList<string>>(programmes.Count);
        foreach (var p in programmes)
        {
            var story = p.Genres.Any(g => Story.IsMatch(g) && !NotStory.IsMatch(g) && !Sport.IsMatch(g));
            var isFilm = IsFilm(p);
            var isSport = !isFilm && !films && (sports || (!story && p.Genres.Any(Sport.IsMatch)));
            var isNews = !isFilm && !isSport && !films
                         && (news || (!story && p.Genres.Any(News.IsMatch) && !p.Genres.Any(Documentary.IsMatch)
                                      && !p.Genres.Any(NewsAndInformation.IsMatch) && !Daytime.IsMatch(about)));

            // A children's genre on a reality or crime channel is the source's mistake.
            var isKids = kids || (p.Genres.Any(Kids.IsMatch) && !p.Genres.Append(about).Any(GrownUp.IsMatch));

            var list = p.Genres.Select(g => g.Trim()).Where(g => g.Length > 0 && !Reserved.Contains(g)).ToList();
            Add(isFilm, words.Movie);
            Add(isSport, words.Sports);
            Add(isNews, words.News);
            Add(isKids, words.Kids);
            result.Add(list.Distinct(StringComparer.OrdinalIgnoreCase).ToList());

            void Add(bool belongs, string word)
            {
                if (belongs)
                {
                    list.Add(word);
                }
            }

            bool IsFilm(ProgrammeFacts f)
            {
                if (f.IsEpisode || f.Minutes < ShortestFilm || f.Minutes > LongestFilm || NamedAfter(f.Title, channel) || f.Genres.Any(NeverFilm.IsMatch))
                {
                    return false;
                }

                var says = f.SaysFilm || f.Genres.Any(FilmGenre.IsMatch);
                if (films)
                {
                    return says || f.Minutes >= ShortestFilmElsewhere;
                }

                if (!says || sports || news)
                {
                    return false;
                }

                if (trustFilms)
                {
                    return true;
                }

                if (doubtful || f.Minutes < ShortestFilmElsewhere || NonStop.IsMatch(channel) || Clips.IsMatch(f.Title))
                {
                    return false;
                }

                // Off the film channels a film needs a film's genre, or at least a year and nothing that says otherwise.
                return story || (f.Year is > 1800 && !f.Genres.Append(about).Any(g => NotStory.IsMatch(g) || Sport.IsMatch(g) || News.IsMatch(g)));
            }
        }

        return result;
    }

    /// <summary>
    /// Whether a channel's "films" can't be films: most are too short, or most are the same title over and over.
    /// </summary>
    private static bool FilmsLookWrong(IReadOnlyList<ProgrammeFacts> programmes)
    {
        var said = programmes.Where(p => p.SaysFilm && !p.IsEpisode).ToList();
        return said.Count >= 4
               && (said.Count(p => p.Minutes < ShortestFilm) * 2 > said.Count
                   || said.GroupBy(p => p.Title, StringComparer.OrdinalIgnoreCase).Max(g => g.Count()) * 2 > said.Count);
    }

    /// <summary>Whether a programme just carries the channel's name, such as "5-Minute Crafts: Best of".</summary>
    private static bool NamedAfter(string title, string channel)
    {
        var name = channel.Trim();
        return name.Length > 0
               && (string.Equals(title.Trim(), name, StringComparison.OrdinalIgnoreCase)
                   || (name.Contains(' ', StringComparison.Ordinal) && title.TrimStart().StartsWith(name, StringComparison.OrdinalIgnoreCase)));
    }
}
