using System.Text.Json;
using TwitchDropsBot.Core.Platform.Shared.Helpers;
using TwitchDropsBot.Core.Platform.Twitch.Models.Abstractions;

namespace TwitchDropsBot.Core.Platform.Twitch.Repository;

/// <summary>
/// Remembers which channels can progress each drop campaign. Twitch stops exposing the
/// channel list of a campaign as soon as it is completed, so without this the same channels
/// have to be watched again after every restart to find out their campaign is already done.
/// </summary>
public class CampaignChannelStore
{
    private const string FileName = "twitch-drops-channels.json";
    private const string GroupKeyPrefix = "group:";

    // Campaigns whose end is unknown are dropped this long after they were last seen
    private static readonly TimeSpan UnknownEndRetention = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string _filePath;
    private Dictionary<string, StoredCampaign> _campaigns;

    public CampaignChannelStore(string? filePath = null)
    {
        _filePath = filePath ?? ConfigPathHelper.GetConfigFilePath(FileName);
        _campaigns = Load();
    }

    public IReadOnlyList<(string CampaignId, IReadOnlyCollection<string> Channels)> GetCampaigns()
    {
        lock (_lock)
        {
            // Entries expire with the campaign, so a campaign of a later event that runs on
            // the same channels is not skipped because of an old one.
            if (Prune())
            {
                Save();
            }

            return _campaigns
                .Select(entry => (entry.Key, (IReadOnlyCollection<string>)entry.Value.Channels))
                .ToList();
        }
    }

    public void Remember(AbstractCampaign campaign)
    {
        var channels = campaign.Allow?.Channels?
            .Select(channel => channel.Name)
            .Where(login => !string.IsNullOrWhiteSpace(login))
            .Select(login => login!.ToLowerInvariant())
            .Distinct()
            .ToList();

        if (channels is null || channels.Count == 0)
        {
            return;
        }

        RememberChannels(campaign.Id, channels, campaign.GetEndDate());
    }

    /// <summary>
    /// Remembers a publisher channel group (e.g. a streamer team) that has no campaign of
    /// its own anymore, so its channels are not watched again during the same event.
    /// </summary>
    public void RememberGroup(string groupKey, IEnumerable<string> channels, DateTime endsAt)
    {
        var logins = channels
            .Where(login => !string.IsNullOrWhiteSpace(login))
            .Select(login => login!.ToLowerInvariant())
            .Distinct()
            .ToList();

        if (string.IsNullOrEmpty(groupKey) || logins.Count == 0)
        {
            return;
        }

        RememberChannels($"{GroupKeyPrefix}{groupKey}", logins, endsAt);
    }

    private void RememberChannels(string campaignId, List<string> channels, DateTime endsAt)
    {
        lock (_lock)
        {
            _campaigns[campaignId] = new StoredCampaign
            {
                Channels = channels,
                EndsAt = endsAt,
                LastSeen = DateTime.UtcNow
            };

            Prune();
            Save();
        }
    }

    private bool Prune()
    {
        var now = DateTime.UtcNow;
        var removed = 0;

        foreach (var campaignId in _campaigns.Keys.ToList())
        {
            var campaign = _campaigns[campaignId];
            var hasKnownEnd = campaign.EndsAt != default && campaign.EndsAt.Year < 9000;

            var expired = hasKnownEnd
                ? campaign.EndsAt <= now
                : now - campaign.LastSeen > UnknownEndRetention;

            if (expired)
            {
                _campaigns.Remove(campaignId);
                removed++;
            }
        }

        return removed > 0;
    }

    private Dictionary<string, StoredCampaign> Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new Dictionary<string, StoredCampaign>();
            }

            return JsonSerializer.Deserialize<Dictionary<string, StoredCampaign>>(File.ReadAllText(_filePath))
                   ?? new Dictionary<string, StoredCampaign>();
        }
        catch (Exception)
        {
            return new Dictionary<string, StoredCampaign>();
        }
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(_filePath, JsonSerializer.Serialize(_campaigns, SerializerOptions));
        }
        catch (Exception)
        {
            // Only a cache: failing to persist it must not stop the bot.
        }
    }

    private class StoredCampaign
    {
        public List<string> Channels { get; set; } = new();
        public DateTime EndsAt { get; set; }
        public DateTime LastSeen { get; set; }
    }
}
