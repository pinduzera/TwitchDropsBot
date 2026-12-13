using System.Text.Json;
using TwitchDropsBot.Core.Platform.Shared.Helpers;
using TwitchDropsBot.Core.Platform.Twitch.Models;

namespace TwitchDropsBot.Core.Platform.Twitch.Repository;

/// <summary>
/// Lists the campaigns that can only be progressed by subscribing or gifting subs, with the
/// date they end. They are not farmable, but it is useful to see which ones were skipped.
/// </summary>
public class SubRequiredCampaignStore
{
    private const string FileName = "twitch-drops-sub-required.json";
    private static readonly TimeSpan UnknownEndRetention = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string _filePath;
    private Dictionary<string, SubCampaign> _campaigns;

    public SubRequiredCampaignStore(string? filePath = null)
    {
        _filePath = filePath ?? ConfigPathHelper.GetConfigFilePath(FileName);
        _campaigns = Load();

        lock (_lock)
        {
            if (Prune())
            {
                Save();
            }
        }
    }

    public IReadOnlyDictionary<string, SubCampaign> GetCampaigns()
    {
        lock (_lock)
        {
            return new Dictionary<string, SubCampaign>(_campaigns);
        }
    }

    public void Remember(DropCampaign campaign, string? gameName = null)
    {
        if (string.IsNullOrEmpty(campaign.Id))
        {
            return;
        }

        var requiredSubs = campaign.TimeBasedDrops?
            .Where(drop => drop is not null && drop.RequiredSubs > 0)
            .Select(drop => drop.RequiredSubs)
            .DefaultIfEmpty(0)
            .Min() ?? 0;

        lock (_lock)
        {
            _campaigns[campaign.Id] = new SubCampaign
            {
                SubRequired = true,
                Name = campaign.Name,
                Game = gameName ?? campaign.Game?.DisplayName ?? campaign.Game?.Name,
                RequiredSubs = requiredSubs,
                EndsAt = campaign.GetEndDate(),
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

    private Dictionary<string, SubCampaign> Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new Dictionary<string, SubCampaign>();
            }

            return JsonSerializer.Deserialize<Dictionary<string, SubCampaign>>(File.ReadAllText(_filePath))
                   ?? new Dictionary<string, SubCampaign>();
        }
        catch (Exception)
        {
            return new Dictionary<string, SubCampaign>();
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
            // Only a report, failing to write it must not stop the bot.
        }
    }

    public class SubCampaign
    {
        public bool SubRequired { get; set; }
        public string? Name { get; set; }
        public string? Game { get; set; }
        public int RequiredSubs { get; set; }
        public DateTime EndsAt { get; set; }
        public DateTime LastSeen { get; set; }
    }
}
