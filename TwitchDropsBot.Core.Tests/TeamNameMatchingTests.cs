using TwitchDropsBot.Core.Platform.Twitch.Bot;

namespace TwitchDropsBot.Core.Tests;

public class TeamNameMatchingTests
{
    [Theory]
    [InlineData("teamspinkyr", "teamspinkyar")]
    [InlineData("teamelmamene", "teamelmamenebackpack")]
    [InlineData("teamgevad1ch", "teamgevad1chbolt")]
    [InlineData("teammyko", "teammykodoor")]
    [InlineData("teamjunin", "teamjuninsap")]
    [InlineData("teams3kox", "teams3koxpython")]
    [InlineData("teampicco", "teampiccoar")]
    public void SameTeamName_MatchesPublisherGroupWithRewardName(string group, string reward)
    {
        Assert.True(TwitchBot.SameTeamName(group, reward));
    }

    [Theory]
    [InlineData("teamspinkyr", "teamalexdiecilauncher")]
    [InlineData("teammyko", "teamoilratslocker")]
    [InlineData("teamjunin", "teamhjune")]
    [InlineData("team", "teammaybe")]
    public void SameTeamName_RejectsDifferentTeams(string group, string reward)
    {
        Assert.False(TwitchBot.SameTeamName(group, reward));
    }
}
