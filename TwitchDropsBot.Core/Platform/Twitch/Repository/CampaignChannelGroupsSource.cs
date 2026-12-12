using System.Net;
using System.Text.RegularExpressions;

namespace TwitchDropsBot.Core.Platform.Twitch.Repository;

public class CampaignChannelGroup
{
    public string Title { get; init; } = string.Empty;
    public List<string> Channels { get; init; } = new();
}

/// <summary>
/// Some publishers list which streamers are allowed to progress each drop, e.g. the Rust
/// drops page groups its streamer drops per team with the matching channels. Twitch does
/// not expose that grouping for campaigns tied to a connected account, so seeding uses it
/// to know which channel to watch for each campaign instead of walking every live channel
/// of the category.
/// </summary>
public class CampaignChannelGroupsSource
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(30);
    private const int MaxChannelsPerGroup = 100;

    // Game slug -> page listing the drops with their channels
    private static readonly Dictionary<string, string> GamePages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rust"] = "https://twitch.facepunch.com/"
    };

    private static readonly Regex SectionSplit = new("class=\"section-header team-header\"", RegexOptions.Compiled);
    private static readonly Regex SingleStreamerMatch =
        new("href=\"https://www\\.twitch\\.tv/([A-Za-z0-9_]+)\"[^>]*class=\"streamer-info\"", RegexOptions.Compiled);
    private static readonly Regex TitleMatch = new("<h1 class=\"title\">([^<]+)</h1>", RegexOptions.Compiled);
    private static readonly Regex ChannelMatch =
        new("href=\"https://www\\.twitch\\.tv/([A-Za-z0-9_]+)\"", RegexOptions.Compiled);

    // The page renders a countdown for the running event, its end is the event end date
    private static readonly Regex CountdownMatch =
        new("setupCountdown\\(\\s*'[^']*'\\s*,\\s*(\\d{10,13})\\s*,\\s*(\\d{10,13})\\s*\\)",
            RegexOptions.Compiled);

    // Twitch pages linked from the footer are not channels
    private static readonly HashSet<string> ReservedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "login", "signup", "download", "drops", "directory", "search", "videos", "settings",
        "subscriptions", "wallet", "prime", "turbo", "activate", "inventory", "friends",
        "messages", "security", "legal", "privacy", "jobs", "p", "store", "creatorcamp"
    };

    private readonly HttpClient _httpClient;
    private readonly object _lock = new();
    private readonly Dictionary<string, (DateTime FetchedAt, List<CampaignChannelGroup> Groups, DateTime? EventEnd)> _cache = new();

    public CampaignChannelGroupsSource(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/139.0.0.0 Safari/537.36");
        }
    }

    /// <summary>
    /// True when a publisher page is known for the game, so its campaigns can be discovered
    /// per channel group instead of by watching random channels.
    /// </summary>
    public bool HasSource(string? gameSlug)
    {
        return !string.IsNullOrEmpty(gameSlug) && GamePages.ContainsKey(gameSlug);
    }

    /// <summary>
    /// Returns the channel groups of a game, or <c>null</c> when the game has no known
    /// source or the page could not be read.
    /// </summary>
    public async Task<List<CampaignChannelGroup>?> GetGroupsAsync(string? gameSlug)
    {
        var page = await GetPageAsync(gameSlug);

        return page?.Groups;
    }

    /// <summary>
    /// End date of the event the page describes, when it can be read from the countdown.
    /// Used to expire knowledge about completed groups with the event.
    /// </summary>
    public async Task<DateTime?> GetEventEndAsync(string? gameSlug)
    {
        var page = await GetPageAsync(gameSlug);

        return page?.EventEnd;
    }

    private async Task<(List<CampaignChannelGroup> Groups, DateTime? EventEnd)?> GetPageAsync(string? gameSlug)
    {
        if (string.IsNullOrEmpty(gameSlug) || !GamePages.TryGetValue(gameSlug, out var url))
        {
            return null;
        }

        lock (_lock)
        {
            if (_cache.TryGetValue(gameSlug, out var cached) &&
                DateTime.UtcNow - cached.FetchedAt < CacheLifetime)
            {
                return (cached.Groups, cached.EventEnd);
            }
        }

        try
        {
            var html = await _httpClient.GetStringAsync(url);
            var groups = Parse(html);
            var eventEnd = ParseEventEnd(html);

            lock (_lock)
            {
                _cache[gameSlug] = (DateTime.UtcNow, groups, eventEnd);
            }

            return (groups, eventEnd);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static DateTime? ParseEventEnd(string html)
    {
        var match = CountdownMatch.Match(html);

        if (!match.Success)
        {
            return null;
        }

        var endsAt = long.TryParse(match.Groups[2].Value, out var timestamp)
            ? timestamp
            : 0;

        if (endsAt <= 0)
        {
            return null;
        }

        // The page writes milliseconds
        if (endsAt > 100000000000)
        {
            endsAt /= 1000;
        }

        var date = DateTimeOffset.FromUnixTimeSeconds(endsAt).UtcDateTime;

        return date > DateTime.UtcNow ? date : null;
    }

    public static List<CampaignChannelGroup> Parse(string html)
    {
        var groups = new List<CampaignChannelGroup>();

        // Boxes that belong to a single streamer (e.g. a broadcast channel), one group each.
        foreach (Match match in SingleStreamerMatch.Matches(html))
        {
            var login = match.Groups[1].Value;

            if (ReservedPaths.Contains(login))
            {
                continue;
            }

            var channel = login.ToLowerInvariant();

            if (groups.All(group => !group.Channels.Contains(channel)))
            {
                groups.Add(new CampaignChannelGroup
                {
                    Title = match.Groups[1].Value,
                    Channels = new List<string> { channel }
                });
            }
        }

        // Team drops: a team header followed by the channels of that team.
        var starts = SectionSplit.Matches(html).Select(match => match.Index).ToList();

        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i];
            var end = i + 1 < starts.Count ? starts[i + 1] : html.Length;
            var section = html[start..end];

            var channels = ChannelMatch.Matches(section)
                .Select(match => match.Groups[1].Value)
                .Where(login => !ReservedPaths.Contains(login))
                .Select(login => login.ToLowerInvariant())
                .Distinct()
                .Take(MaxChannelsPerGroup)
                .ToList();

            if (channels.Count == 0)
            {
                continue;
            }

            var title = TitleMatch.Match(section);
            groups.Add(new CampaignChannelGroup
            {
                Title = title.Success ? title.Groups[1].Value.Trim() : string.Empty,
                Channels = channels
            });
        }

        return groups;
    }
}
