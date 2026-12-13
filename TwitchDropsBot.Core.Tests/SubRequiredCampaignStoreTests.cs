using TwitchDropsBot.Core.Platform.Twitch.Models;
using TwitchDropsBot.Core.Platform.Twitch.Repository;

namespace TwitchDropsBot.Core.Tests;

public class SubRequiredCampaignStoreTests
{
    [Fact]
    public void Remember_KeepsSubRequiredCampaignWithEndDate()
    {
        var path = Path.Combine(Path.GetTempPath(), $"drops-sub-{Guid.NewGuid():N}.json");

        try
        {
            var endsAt = DateTime.UtcNow.AddDays(2);
            var campaign = new DropCampaign
            {
                Id = "sub-campaign",
                Name = "Rustmas 2026",
                Game = new Game { DisplayName = "Rust" },
                EndAt = endsAt,
                TimeBasedDrops = new List<TimeBasedDrop>
                {
                    new() { Id = "drop-1", Name = "Rustmas 2026", RequiredSubs = 1, RequiredMinutesWatched = 0 }
                }
            };

            new SubRequiredCampaignStore(path).Remember(campaign, "Rust");

            var stored = Assert.Single(new SubRequiredCampaignStore(path).GetCampaigns().Values);

            Assert.True(stored.SubRequired);
            Assert.Equal("Rustmas 2026", stored.Name);
            Assert.Equal("Rust", stored.Game);
            Assert.Equal(1, stored.RequiredSubs);
            Assert.Equal(endsAt, stored.EndsAt);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GetCampaigns_DropsEntriesWhoseCampaignHasEnded()
    {
        var path = Path.Combine(Path.GetTempPath(), $"drops-sub-{Guid.NewGuid():N}.json");

        try
        {
            var store = new SubRequiredCampaignStore(path);

            store.Remember(new DropCampaign
            {
                Id = "ended",
                Name = "Old sub campaign",
                EndAt = DateTime.UtcNow.AddMinutes(-1),
                TimeBasedDrops = new List<TimeBasedDrop>()
            });

            Assert.Empty(new SubRequiredCampaignStore(path).GetCampaigns());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
