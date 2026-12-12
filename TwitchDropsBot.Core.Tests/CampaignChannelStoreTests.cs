using TwitchDropsBot.Core.Platform.Twitch.Models;
using TwitchDropsBot.Core.Platform.Twitch.Models.Abstractions;
using TwitchDropsBot.Core.Platform.Twitch.Repository;

namespace TwitchDropsBot.Core.Tests;

public class CampaignChannelStoreTests
{
    private class TestCampaign : AbstractCampaign
    {
        public override Task<bool> IsCompleted(Inventory inventory, TwitchGqlRepository repository)
        {
            return Task.FromResult(false);
        }
    }

    [Fact]
    public void Remember_ThenReload_KeepsChannelsOfCampaign()
    {
        var path = Path.Combine(Path.GetTempPath(), $"drops-channels-{Guid.NewGuid():N}.json");

        try
        {
            var campaign = new TestCampaign
            {
                Id = "campaign-1",
                EndsAt = DateTime.UtcNow.AddDays(1),
                Allow = new DropCampaignACL
                {
                    Channels = new List<Channel>
                    {
                        new() { Name = "Alpha_One" },
                        new() { Name = "beta_two" }
                    }
                }
            };

            new CampaignChannelStore(path).Remember(campaign);

            var reloaded = new CampaignChannelStore(path).GetCampaigns();

            var stored = Assert.Single(reloaded);
            Assert.Equal("campaign-1", stored.CampaignId);
            Assert.Equal(new[] { "alpha_one", "beta_two" }, stored.Channels.OrderBy(channel => channel));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Remember_CampaignWithoutChannels_IsNotStored()
    {
        var path = Path.Combine(Path.GetTempPath(), $"drops-channels-{Guid.NewGuid():N}.json");

        try
        {
            var campaign = new TestCampaign
            {
                Id = "campaign-2",
                EndsAt = DateTime.UtcNow.AddDays(1)
            };

            new CampaignChannelStore(path).Remember(campaign);

            Assert.Empty(new CampaignChannelStore(path).GetCampaigns());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GetCampaigns_DropsEntriesWhoseCampaignHasEnded()
    {
        var path = Path.Combine(Path.GetTempPath(), $"drops-channels-{Guid.NewGuid():N}.json");

        try
        {
            var store = new CampaignChannelStore(path);

            store.Remember(new TestCampaign
            {
                Id = "ended",
                EndsAt = DateTime.UtcNow.AddMinutes(-1),
                Allow = new DropCampaignACL { Channels = new List<Channel> { new() { Name = "old_team" } } }
            });

            store.Remember(new TestCampaign
            {
                Id = "running",
                EndsAt = DateTime.UtcNow.AddDays(1),
                Allow = new DropCampaignACL { Channels = new List<Channel> { new() { Name = "current_team" } } }
            });

            var campaigns = new CampaignChannelStore(path).GetCampaigns();

            var stored = Assert.Single(campaigns);
            Assert.Equal("running", stored.CampaignId);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RememberGroup_IsLoadedAndExpiresWithTheEvent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"drops-channels-{Guid.NewGuid():N}.json");

        try
        {
            var store = new CampaignChannelStore(path);

            store.RememberGroup("rust:teamhjune", new[] { "Blooprint", "froSt_" }, DateTime.UtcNow.AddDays(2));
            store.RememberGroup("rust:oldteam", new[] { "gone_team" }, DateTime.UtcNow.AddMinutes(-1));

            var stored = Assert.Single(new CampaignChannelStore(path).GetCampaigns());

            Assert.Equal("group:rust:teamhjune", stored.CampaignId);
            Assert.Equal(new[] { "blooprint", "frost_" }, stored.Channels.OrderBy(channel => channel));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
