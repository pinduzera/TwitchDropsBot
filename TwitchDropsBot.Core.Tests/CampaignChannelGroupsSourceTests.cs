using TwitchDropsBot.Core.Platform.Twitch.Repository;

namespace TwitchDropsBot.Core.Tests;

public class CampaignChannelGroupsSourceTests
{
    private const string Html = """
        <div class="section drops" id="drops">
            <h1 class="title">General Drops <span>(1)</span></h1>
            <div class="drops-container general-drops-grid">
                <a href="" class="drop-box">
                    <span class="drop-type">General Drop</span>
                </a>
            </div>
        </div>

        <div class="section drops streamer-drops campaign campaign-0">
            <h1 class="title">Streamer Drops</h1>
            <div class="drops-container is-row-4" data-streamer-drops>
                <div class="drop-box">
                    <a href="https://www.twitch.tv/TwitchRivals" class="streamer-info" target="_blank">
                        <span class="streamer-name">TwitchRivals</span>
                    </a>
                    <span class="drop-type">Broadcast MP5</span>
                </div>
            </div>
        </div>

        <div class="section drops campaign campaign-0">
            <div class="team-drops">
                <div class="section-header team-header">
                    <h1 class="title">Team Alpha</h1>
                    <div class="tags">
                        <a href="https://www.twitch.tv/alpha_one" class="tag is-live">alpha_one</a>
                        <a href="https://www.twitch.tv/AlphaTwo" class="tag">AlphaTwo</a>
                        <a href="https://www.twitch.tv/alpha_one" class="tag">alpha_one</a>
                    </div>
                </div>
                <div class="section-header team-header">
                    <h1 class="title">Team Beta</h1>
                    <div class="tags">
                        <a href="https://www.twitch.tv/beta_one" class="tag">beta_one</a>
                        <a href="https://www.twitch.tv/beta_two" class="tag">beta_two</a>
                    </div>
                </div>
            </div>
            <a href="https://www.twitch.tv/login">login</a>
            <a href="https://www.twitch.tv/drops/campaigns">campaigns</a>
        </div>
        """;

    [Fact]
    public void Parse_ReturnsOneGroupPerStreamerBox()
    {
        var groups = CampaignChannelGroupsSource.Parse(Html);

        Assert.Equal(new[] { "TwitchRivals", "Team Alpha", "Team Beta" }, groups.Select(group => group.Title));
    }

    [Fact]
    public void Parse_KeepsChannelsOfEachGroupWithoutDuplicates()
    {
        var groups = CampaignChannelGroupsSource.Parse(Html);

        Assert.Equal(new[] { "twitchrivals" }, groups[0].Channels);
        Assert.Equal(new[] { "alpha_one", "alphatwo" }, groups[1].Channels);
        Assert.Equal(new[] { "beta_one", "beta_two" }, groups[2].Channels);
    }

    [Fact]
    public void Parse_IgnoresGeneralDropsAndNonChannelLinks()
    {
        var groups = CampaignChannelGroupsSource.Parse(Html);

        var allChannels = groups.SelectMany(group => group.Channels).ToList();

        Assert.DoesNotContain("login", allChannels);
        Assert.DoesNotContain("campaigns", allChannels);
        Assert.DoesNotContain(groups, group => group.Title.StartsWith("General", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseEventEnd_ReadsCountdownEndDate()
    {
        var start = new DateTimeOffset(2026, 12, 9, 18, 45, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2030, 12, 13, 23, 59, 0, TimeSpan.Zero);
        var html = $"<script>setupCountdown('.campaign-0', {start.ToUnixTimeMilliseconds()}, {end.ToUnixTimeMilliseconds()});</script>";

        var eventEnd = CampaignChannelGroupsSource.ParseEventEnd(html);

        Assert.NotNull(eventEnd);
        Assert.Equal(end.UtcDateTime, eventEnd!.Value);
    }

    [Fact]
    public void ParseEventEnd_WithoutCountdown_ReturnsNull()
    {
        Assert.Null(CampaignChannelGroupsSource.ParseEventEnd("<html></html>"));
    }
}
