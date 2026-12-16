using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TwitchDropsBot.Core.Platform.Shared.Bots;
using TwitchDropsBot.Core.Platform.Shared.Exceptions;
using TwitchDropsBot.Core.Platform.Shared.Services;
using TwitchDropsBot.Core.Platform.Shared.Settings;
using TwitchDropsBot.Core.Platform.Twitch.Models;
using TwitchDropsBot.Core.Platform.Twitch.Models.Abstractions;
using TwitchDropsBot.Core.Platform.Twitch.Models.Extensions;
using TwitchDropsBot.Core.Platform.Twitch.Repository;
using TwitchDropsBot.Core.Platform.Twitch.Settings;
using TwitchDropsBot.Core.Platform.Twitch.Utils;

namespace TwitchDropsBot.Core.Platform.Twitch.Bot;

public class TwitchBot : BaseBot<TwitchUser>
{
    // Only way for now to get refresh settings for each run
    private TwitchSettings TwitchSettings
    {
        get
        {
            if (_botSettings is null)
            {
                throw new Exception("BotSettings is null");
            }

            return _botSettings.CurrentValue.TwitchSettings;
        }
    }

    // Twitch can split one event into several campaigns, each tied to its own set of
    // channels (e.g. per streamer team), so seeding has to probe more than one channel.
    private const int SeedChannelLimit = 2;
    private const int SeedAllChannelLimit = 6;
    private const int SeedChannelWatchTicks = 3;
    private const int SeedTimeBudgetMinutes = 4;
    private const int DiscoveryTimeBudgetMinutes = 6;
    private const int GameDiscoveryBudgetMinutes = 12;
    private const int SeedRetryMinutes = 60;

    // Nothing left to watch: re-check only every two hours instead of every waiting period.
    private static readonly TimeSpan NoCampaignLeftRetryDelay = TimeSpan.FromHours(2);
    private const int SeedNoCampaignRetryMinutes = 360;
    private static readonly TimeSpan SeedChannelWatchInterval = TimeSpan.FromSeconds(30);

    private List<AbstractCampaign> finishedCampaigns;
    private IOptionsMonitor<BotSettings> _botSettings;
    private List<string> _gamesToCheck;
    private readonly Dictionary<string, DateTime> _failedRewardCodeModals = new();
    private readonly SemaphoreSlim _inventoryClaimLock = new(1, 1);
    private readonly SemaphoreSlim _inventorySnapshotLock = new(1, 1);

    public TwitchBot(
        TwitchUser user,
        ILogger logger,
        NotificationService notificationService,
        IOptionsMonitor<BotSettings> botSettings
    ) : base(user, logger, notificationService, botSettings)
    {
        finishedCampaigns = new List<AbstractCampaign>();

        _botSettings = botSettings;

        _gamesToCheck = new List<string>();
    }

    // Restores the channel lists of previously seen campaigns, including the ones that were
    // already completed: Twitch does not expose those anymore, but their channels are known
    // to run nothing new, so seeding does not have to watch them again. Rebuilt every pass so
    // entries whose campaign has ended stop having an effect.
    private void LoadCampaignChannels()
    {
        _channelCampaigns.Clear();
        _seenCampaignIds.Clear();

        foreach (var (campaignId, channels) in _campaignChannelStore.GetCampaigns())
        {
            if (string.IsNullOrEmpty(campaignId))
            {
                continue;
            }

            _seenCampaignIds.Add(campaignId);

            foreach (var channel in channels)
            {
                if (!_channelCampaigns.TryGetValue(channel, out var campaignIds))
                {
                    campaignIds = new HashSet<string>();
                    _channelCampaigns[channel] = campaignIds;
                }

                campaignIds.Add(campaignId);
            }
        }
    }

    public override List<String> GetUserFavoriteGames()
    {
        var user = BotSettings.CurrentValue.TwitchSettings.TwitchUsers.Find(user => user.Id == BotUser.Id);

        return user.FavouriteGames;
    }

    protected override async Task StartAsync()
    {
        // Refresh data
        var userFavoriteGames = GetUserFavoriteGames();

        _gamesToCheck = userFavoriteGames.Count > 0
            ? userFavoriteGames
            : _botSettings.CurrentValue.FavouriteGames;

        LoadCampaignChannels();

        BotUser.OnlyFavouriteGames = TwitchSettings.OnlyFavouriteGames;
        BotUser.OnlyConnectedAccounts = TwitchSettings.OnlyConnectedAccounts;

        // Get campaigns
        var thingsToWatch = await BotUser.TwitchRepository.FetchDropsAsync();
        var inventory = await BotUser.TwitchRepository.FetchInventoryDropsAsync();
        DateTime now = DateTime.Now;

        // Fallback for accounts where Twitch returns an empty drops dashboard
        // (ViewerDropsDashboard can be empty while Inventory still lists in-progress campaigns).
        if (inventory?.DropCampaignsInProgress is { Count: > 0 })
        {
            var existingCampaignIds = new HashSet<string>(thingsToWatch.Select(c => c.Id));
            var favouriteGamesSet = BotUser.FavouriteGames.Select(game => game.ToLower()).ToHashSet();

            foreach (var inProgressCampaign in inventory.DropCampaignsInProgress)
            {
                RememberCampaignChannels(inProgressCampaign);

                if (inProgressCampaign.Status != "ACTIVE" || existingCampaignIds.Contains(inProgressCampaign.Id))
                {
                    continue;
                }

                if (!HasWatchBasedDrop(inProgressCampaign))
                {
                    // Subscription only campaign: watching cannot progress it.
                    Logger.LogDebug("Skipping {name}, its drops require a subscription", inProgressCampaign.Name);
                    _subRequiredCampaignStore.Remember(inProgressCampaign);
                    continue;
                }

                if (inProgressCampaign.Game is not null)
                {
                    var gameName = (inProgressCampaign.Game.DisplayName ?? inProgressCampaign.Game.Name ?? string.Empty)
                        .ToLower();
                    if (favouriteGamesSet.Contains(gameName) ||
                        favouriteGamesSet.Contains((inProgressCampaign.Game.Slug ?? string.Empty).ToLower()))
                    {
                        inProgressCampaign.Game.IsFavorite = true;
                    }
                }

                thingsToWatch.Add(inProgressCampaign);
            }
        }

        finishedCampaigns.RemoveAll(campaign =>
            campaign.EndAt.HasValue && campaign.EndAt.Value.ToLocalTime().AddHours(1) < now);

        Logger.LogInformation($"Removing {finishedCampaigns.Count} finished campaigns...");
        thingsToWatch.RemoveAll(campaign => finishedCampaigns.Any(finished => finished.Id == campaign.Id));

        BotUser.Inventory = inventory;
        BotUser.Status = BotStatus.Seeking;

        await CheckForClaim(inventory);
        await RefreshInventoryAsync(claimRewards: false);

        var seedAttempted = false;

        if (thingsToWatch.Count == 0)
        {
            seedAttempted = true;
            var seededCampaign = await TrySeedNewCampaignAsync();

            if (seededCampaign is not null)
            {
                thingsToWatch.Add(seededCampaign);
            }
            else
            {
                throw new NoBroadcasterOrNoCampaignLeft(
                    "No campaign left to watch.", NoCampaignLeftRetryDelay);
            }
        }

        if (BotUser.OnlyConnectedAccounts)
        {
            thingsToWatch.RemoveAll(x =>
                x is DropCampaign dropCampaign && !dropCampaign.Self.IsAccountConnected &&
                dropCampaign.AccountLinkURL != "https://twitch.tv/");
        }

        if (BotUser.OnlyFavouriteGames)
        {
            thingsToWatch.RemoveAll(x => !x.Game?.IsFavorite ?? false);
        }

        // Assuming you have a list of favorite game names
        SortCampaignsByPriority(thingsToWatch);

        Logger.LogDebug("Priority queue: {names}",
            string.Join("; ", thingsToWatch.Select(c => $"{c.Name} [{(c.Game?.DisplayName ?? c.Game?.Name)}]")));

        // Proactively look for new campaigns of favourite games that are not in the list yet
        await TryDiscoverNewCampaignsAsync(thingsToWatch);

        // The game that is about to be watched has all of its campaigns registered first, so
        // the remaining ones are queued instead of being discovered between two campaigns.
        var nextCampaign = thingsToWatch.FirstOrDefault(campaign =>
            !string.IsNullOrEmpty(campaign.Game?.DisplayName ?? campaign.Game?.Name));
        var nextGame = nextCampaign?.Game?.DisplayName ?? nextCampaign?.Game?.Name;

        if (nextGame is not null &&
            _gamesToCheck.Contains(nextGame, StringComparer.OrdinalIgnoreCase) &&
            ShouldStartAllCampaignsOfGame(nextGame, nextCampaign!.Game?.Slug, thingsToWatch))
        {
            await StartAllCampaignsOfGameAsync(nextGame, thingsToWatch);
        }

        TimeBasedDrop? timeBasedDrop = null;
        DropCurrentSession? dropCurrentSession = null;
        DropsRewardGroup? dropCurrentRewardGroup = null;
        User? broadcaster = null;
        AbstractCampaign? campaign = null;
        var startedCampaigns = 0;

        do
        {
            if (thingsToWatch.Count == 0)
            {
                if (seedAttempted)
                {
                    throw new NoBroadcasterOrNoCampaignLeft(
                        "No campaign left to watch.", NoCampaignLeftRetryDelay);
                }

                seedAttempted = true;
                var seededCampaign = await TrySeedNewCampaignAsync();

                if (seededCampaign is not null)
                {
                    thingsToWatch.Add(seededCampaign);
                }
                else
                {
                    throw new NoBroadcasterOrNoCampaignLeft(
                        "No campaign left to watch.", NoCampaignLeftRetryDelay);
                }
            }

            (campaign, broadcaster) = await SelectBroadcasterAsync(thingsToWatch, inventory);

            if (campaign is null)
            {
                Logger.LogInformation("No campaign found.");
                if (thingsToWatch.Count == 1)
                {
                    throw new NoBroadcasterOrNoCampaignLeft();
                }

                continue;
            }

            if (broadcaster is null)
            {
                Logger.LogInformation("No broadcaster found for this campaign.");
                thingsToWatch.Remove(campaign);
                continue;
            }


            /*
                dropCurrentSession = await CheckDropCurrentSession(broadcaster, campaign);

                if (dropCurrentSession is null)
                {
                    thingsToWatch.Remove(campaign);
                    continue;
                }

                if (dropCurrentSession.CurrentMinutesWatched > dropCurrentSession.RequiredMinutesWatched)
                {
                    Logger.LogInformation("CurrentMinutesWatched > requiredMinutesWatched, skipping");
                    thingsToWatch.Remove(campaign);
                    continue;
                }

                if (string.IsNullOrEmpty(dropCurrentSession.DropId))
                {
                    Logger.LogInformation("DropId is null or empty, skipping");
                    thingsToWatch.Remove(campaign);
                    continue;
                }

                if (dropCurrentSession.Channel.Id != broadcaster.Id)
                {
                    Logger.LogInformation(
                        $"DropCurrentSession found but not the right channel ({dropCurrentSession.Channel.Name} instead of {broadcaster.Login}), changing...");
                    dropCurrentSession = await BotUser.TwitchRepository.FetchCurrentSessionContextAsync(broadcaster);
                    if (dropCurrentSession is null)
                    {
                        Logger.LogInformation("Can't fetch new current drop session");
                        thingsToWatch.Remove(campaign);
                        continue;
                    }
                }

                timeBasedDrop = campaign.FindTimeBasedDrop(dropCurrentSession.DropId);
            */

            dropCurrentRewardGroup = await CheckDropProgress(broadcaster, campaign);

            if (dropCurrentRewardGroup is null)
            {
                // No progress on this campaign yet: it was never started on this account.
                // Start it by watching the broadcaster for a couple of minutes, then re-check.
                if (campaign is DropCampaign dropCampaign &&
                    dropCampaign.Self?.IsAccountConnected != false &&
                    startedCampaigns < 2 &&
                    !(_campaignStartFailures.TryGetValue(campaign.Id, out var lastStartFailure) &&
                      (DateTime.UtcNow - lastStartFailure).TotalMinutes < 60))
                {
                    startedCampaigns++;
                    dropCurrentRewardGroup = await TryStartCampaignAsync(broadcaster, campaign);
                }
            }

            if (dropCurrentRewardGroup is null)
            {
                _campaignStartFailures[campaign.Id] = DateTime.UtcNow;
                thingsToWatch.Remove(campaign);
                continue;
            }

            if (dropCurrentRewardGroup.Self.CurrentMinutesWatched >
                dropCurrentRewardGroup.ProgressCriteria.Requirements.MinutesWatched)
            {
                Logger.LogInformation("CurrentMinutesWatched > requiredMinutesWatched, skipping");
                thingsToWatch.Remove(campaign);
                continue;
            }

            if (string.IsNullOrEmpty(dropCurrentRewardGroup.Id))
            {
                Logger.LogInformation("DropId is null or empty, skipping");
                thingsToWatch.Remove(campaign);
                continue;
            }

            timeBasedDrop = campaign.FindTimeBasedDrop(dropCurrentRewardGroup.Id);

            if (timeBasedDrop is null)
            {
                Logger.LogInformation("Time based drop not found, skipping");
                thingsToWatch.Remove(campaign);
                continue;
            }

            Logger.LogInformation($"Time based drops : {timeBasedDrop.Name}");
            // } while (timeBasedDrop is null || dropCurrentSession is null || broadcaster is null || campaign is null);
        } while (timeBasedDrop is null || dropCurrentRewardGroup is null || broadcaster is null || campaign is null);


        BotUser.CurrentTimeBasedDrop = timeBasedDrop;
        BotUser.CurrentCampaign = campaign;
        BotUser.CurrentBroadcaster = broadcaster;
        BotUser.CurrentDropCurrentSession = dropCurrentSession;

        BotUser.Status = BotStatus.Watching;
        Logger.LogInformation(
            $"Current drop campaign: {campaign.Name} ({campaign.Game?.DisplayName}), watching {broadcaster.Login} | {broadcaster.Id}");
        try
        {
            await WatchStreamAsync(broadcaster, dropCurrentRewardGroup, campaign);
        }
        finally
        {
            await RefreshInventoryAsync(claimRewards: true);
        }

        Logger.LogDebug("Loop ended");
    }

    public async Task RefreshInventoryAsync(bool claimRewards = false)
    {
        var refreshLock = claimRewards ? _inventoryClaimLock : _inventorySnapshotLock;

        await refreshLock.WaitAsync();
        try
        {
            var inventory = await BotUser.TwitchRepository.FetchInventoryDropsAsync();
            if (inventory is null)
            {
                Logger.LogWarning("Inventory refresh returned null for {login}", BotUser.Login);
                return;
            }

            if (claimRewards)
            {
                await CheckForClaim(inventory);
                inventory = await BotUser.TwitchRepository.FetchInventoryDropsAsync() ?? inventory;
            }

            BotUser.Inventory = inventory;
            Logger.LogDebug("Inventory refreshed: {campaigns} campaigns, {drops} drops, {earned} earned",
                inventory.DropCampaignsInProgress?.Count ?? 0,
                inventory.DropCampaignsInProgress?.Where(c => c is not null).Sum(c => c.TimeBasedDrops?.Count ?? 0) ?? 0,
                inventory.EarnedDropRewards?.Edges?.Count ?? 0);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to refresh inventory");
        }
        finally
        {
            refreshLock.Release();
        }
    }

    // Seed a campaign for the given favourite game: find live streams with drops enabled
    // and watch them briefly so a campaign appears in the Inventory and can be farmed
    // normally afterwards. Consecutive calls walk down the channel list, so campaigns tied
    // to different channels (e.g. one per streamer team) are picked up one after another.
    private async Task<AbstractCampaign?> TrySeedCampaignForGameAsync(string gameName,
        ISet<string>? knownCampaignIds = null, DateTime? deadline = null,
        int channelLimit = SeedChannelLimit)
    {
        var gameKey = gameName.ToLower();
        var anyChannelHadCampaigns = false;

        try
        {
            var game = await BotUser.TwitchRepository.FetchGameByNameAsync(gameName);

            if (game is null || string.IsNullOrEmpty(game.Slug))
            {
                return null;
            }

            // Live streams with drops enabled for this game
            var directoryGame = await BotUser.TwitchRepository.FetchDirectoryPageGameAsync(game.Slug, true);

            var edges = directoryGame?.Streams?.Edges;

            if (edges is null || edges.Count == 0)
            {
                return null;
            }

            var liveChannels = edges
                .OrderByDescending(x => x.Node.ViewersCount)
                .Select(x => x.Node.Broadcaster)
                .Where(x => x is not null)
                .ToList();

            var coveredChannels = knownCampaignIds is null
                ? 0
                : liveChannels.Count(x => IsChannelCoveredByKnownCampaigns(x.Login, knownCampaignIds));

            if (coveredChannels > 0)
            {
                Logger.LogDebug(
                    "Skipping {count} {gameName} channel(s) belonging to campaigns that are already known",
                    coveredChannels, gameName);
            }

            // Publishers that list their drops (e.g. the Rust drops page) group the streamers
            // per campaign, which is far cheaper to probe than every live channel of the game.
            var channelGroups = await _campaignChannelGroupsSource.GetGroupsAsync(game.Slug);
            var groupOfChannel = new Dictionary<string, string>();
            var groupChannels = channelGroups is { Count: > 0 }
                ? channelGroups.SelectMany(group => group.Channels).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>();
            var groupEndsAt = await _campaignChannelGroupsSource.GetEventEndAsync(game.Slug) ??
                              DateTime.UtcNow.AddDays(7);

            List<User> candidates;

            if (channelGroups is { Count: > 0 })
            {
                candidates = SelectGroupCandidates(gameKey, channelGroups, liveChannels, knownCampaignIds,
                    groupOfChannel, channelLimit, groupEndsAt);

                // Campaigns the publisher page does not list (new ones, sitewide drops) still
                // have to be found, so one category channel is probed on top of the groups.
                // Channels that belong to a group are left to the group logic above.
                if (ShouldProbeUnlistedCampaign(gameKey))
                {
                    var unlistedChannel = SelectDirectoryCandidates(gameKey, liveChannels, knownCampaignIds, 1)
                        .FirstOrDefault(channel => !groupChannels.Contains(channel.Login ?? string.Empty) &&
                                                   candidates.All(candidate => candidate.Id != channel.Id));

                    if (unlistedChannel is not null)
                    {
                        MarkUnlistedCampaignProbed(gameKey);
                        candidates.Add(unlistedChannel);
                    }
                }
            }
            else
            {
                candidates = SelectDirectoryCandidates(gameKey, liveChannels, knownCampaignIds, channelLimit);
            }

            foreach (var broadcaster in candidates)
            {
                if (deadline.HasValue && DateTime.UtcNow > deadline.Value)
                {
                    Logger.LogDebug("Out of time while seeding {gameName}, will continue later", gameName);
                    return null;
                }

                MarkChannelAttempted(gameKey, broadcaster.Id);

                groupOfChannel.TryGetValue(broadcaster.Id, out var groupKey);

                try
                {
                    // Cheap check first: the directory's DROPS_ENABLED filter is not
                    // per-viewer, so skip channels that run no drop campaign at all instead
                    // of burning watch time on them. Zero minute (subscription only) campaigns
                    // are kept for games with a publisher page, where Twitch hides the real
                    // account-linked campaigns behind them.
                    var relaxedCheck = _campaignChannelGroupsSource.HasSource(game.Slug);
                    var availableDrops =
                        await BotUser.TwitchRepository.FetchAvailableDropsAsync(broadcaster.Id, relaxedCheck);

                    var hasAnyCampaign = availableDrops is { Count: > 0 } &&
                                         availableDrops.Any(campaign => campaign.Summary?.IsRewardCampaign != true);
                    var hasWatchCampaign = availableDrops is { Count: > 0 } &&
                                           availableDrops.Any(campaign =>
                                               campaign.Summary?.IsRewardCampaign != true &&
                                               HasWatchBasedDrop(campaign));

                    // On a channel outside the publisher groups a subscription only campaign is
                    // the only thing a probe can reveal, and that one is already known, so it
                    // is not worth watching. A group channel may still hide a real campaign.
                    var isGroupCandidate = groupOfChannel.ContainsKey(broadcaster.Id);
                    var hasSeedableCampaign = hasWatchCampaign || (hasAnyCampaign && isGroupCandidate);

                    if (!hasSeedableCampaign)
                    {
                        if (hasAnyCampaign)
                        {
                            foreach (var subCampaign in availableDrops!.Where(campaign =>
                                         !HasWatchBasedDrop(campaign)))
                            {
                                _subRequiredCampaignStore.Remember(subCampaign, gameName);
                            }
                        }

                        Logger.LogDebug(
                            "No seedable drop campaign on {broadcaster} ({gameName}), skipping channel",
                            broadcaster.Login, gameName);
                        MarkGroupProbed(gameKey, groupKey, GroupRetryInterval);
                        continue;
                    }

                    Logger.LogInformation(
                        "Seeding a new campaign: watching {broadcaster} ({gameName})...",
                        broadcaster.Login, gameName);

                    anyChannelHadCampaigns = true;

                    for (var i = 0; i < SeedChannelWatchTicks; i++)
                    {
                        await BotUser.WatchManager.WatchStreamAsync(broadcaster, game);
                        await Task.Delay(SeedChannelWatchInterval);
                    }

                    BotUser.WatchManager.Close();
                    await Task.Delay(TimeSpan.FromSeconds(10));

                    var inventory = await BotUser.TwitchRepository.FetchInventoryDropsAsync();

                    var gameCampaigns = inventory?.DropCampaignsInProgress?
                        .Where(campaign =>
                            campaign.Status == "ACTIVE" &&
                            campaign.Game is not null &&
                            (string.Equals(campaign.Game.Slug, game.Slug, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(campaign.Game.DisplayName ?? campaign.Game.Name, gameName,
                                 StringComparison.OrdinalIgnoreCase)))
                        .ToList() ?? new List<DropCampaign>();

                    // Keep a report of the campaigns that can only be earned with subs.
                    foreach (var campaign in gameCampaigns.Where(campaign => !HasWatchBasedDrop(campaign)))
                    {
                        _subRequiredCampaignStore.Remember(campaign, gameName);
                    }

                    gameCampaigns.RemoveAll(campaign => !HasWatchBasedDrop(campaign));

                    // Learn the channel list of everything this probe revealed, so the rest of
                    // the team is skipped instead of being watched one channel at a time.
                    foreach (var gameCampaign in gameCampaigns)
                    {
                        RememberCampaignChannels(gameCampaign);
                    }

                    var seededCampaign = gameCampaigns.FirstOrDefault(campaign =>
                        knownCampaignIds is null || !knownCampaignIds.Contains(campaign.Id));

                    if (seededCampaign is not null)
                    {
                        seededCampaign.Game!.IsFavorite = true;
                        MarkGroupProbed(gameKey, groupKey, GroupRetryInterval);
                        Logger.LogInformation("New campaign seeded: {name} ({gameName})", seededCampaign.Name, gameName);
                        return seededCampaign;
                    }

                    // Nothing new on this channel: the group's campaign is already known or
                    // already completed, so leave the group alone for a long time.
                    MarkGroupProbed(gameKey, groupKey, GroupCompletedRetryInterval);

                    Logger.LogDebug(
                        "Watched {broadcaster} ({gameName}) but no new campaign showed up, trying another channel",
                        broadcaster.Login, gameName);
                }
                catch (StreamOffline)
                {
                    BotUser.WatchManager.Close();
                    MarkGroupProbed(gameKey, groupKey, GroupRetryInterval);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to seed a campaign for {gameName}", gameName);
        }

        // Nothing new showed up: rest this game for a while. Channels are only remembered
        // for a few hours, so ones that were offline or not streaming drops get retried.
        // A game whose channels run no drop campaign at all is left alone for much longer.
        _seedRetryAfter[gameKey] = DateTime.UtcNow +
                                   (anyChannelHadCampaigns
                                       ? TimeSpan.FromMinutes(SeedRetryMinutes)
                                       : TimeSpan.FromMinutes(SeedNoCampaignRetryMinutes));

        return null;
    }

    // When there is nothing to watch, try to seed campaigns for favourite games.
    private async Task<AbstractCampaign?> TrySeedNewCampaignAsync()
    {
        var seedingStartedAt = DateTime.UtcNow;

        foreach (var gameName in _gamesToCheck)
        {
            var gameKey = gameName.ToLower();

            // A game whose last seeding attempt found nothing is left alone for a while
            // instead of being probed again on every wake up.
            if (_seedRetryAfter.TryGetValue(gameKey, out var retryAfter) && DateTime.UtcNow < retryAfter)
            {
                continue;
            }

            if ((DateTime.UtcNow - seedingStartedAt).TotalMinutes > DiscoveryTimeBudgetMinutes)
            {
                break;
            }

            var deadline = DateTime.UtcNow.AddMinutes(SeedTimeBudgetMinutes);
            var seededCampaign = await TrySeedCampaignForGameAsync(gameName, deadline: deadline);

            if (seededCampaign is not null)
            {
                return seededCampaign;
            }
        }

        return null;
    }

    // Order the watch list: campaigns of favourite games come first, in the order the games
    // are configured, then everything else by end date.
    private void SortCampaignsByPriority(List<AbstractCampaign> campaigns)
    {
        var ordered = campaigns
            .OrderBy(campaign => GetCampaignPriority(campaign))
            .ThenBy(campaign => campaign.GetEndDate())
            .ToList();

        campaigns.Clear();
        campaigns.AddRange(ordered);
    }

    private int GetCampaignPriority(AbstractCampaign campaign)
    {
        if (campaign.Game?.IsFavorite != true)
        {
            return int.MaxValue;
        }

        var gameName = campaign.Game.DisplayName ?? campaign.Game.Name;

        if (string.IsNullOrEmpty(gameName))
        {
            return int.MaxValue;
        }

        for (var i = 0; i < _gamesToCheck.Count; i++)
        {
            if (string.Equals(_gamesToCheck[i], gameName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    // How many campaigns of a game are known right now. More than one means Twitch splits
    // the game into per-channel campaign sets, which is worth probing harder for.
    private int CountCampaignsOfGame(IEnumerable<AbstractCampaign> campaigns, string gameName)
    {
        return campaigns
            .Concat(finishedCampaigns)
            .Count(campaign => string.Equals(
                campaign.Game?.DisplayName ?? campaign.Game?.Name, gameName, StringComparison.OrdinalIgnoreCase));
    }

    // A campaign is only worth watching when it has at least one drop that progresses by
    // watching; subscription-only campaigns (e.g. "subscribe to earn drops") never do.
    private static bool HasWatchBasedDrop(DropCampaign campaign)
    {
        return campaign.TimeBasedDrops?.Any(drop =>
            drop is not null && drop.RequiredSubs == 0 && drop.RequiredMinutesWatched > 0) == true;
    }

    // Enumerating every campaign of a game only pays off when the publisher lists the
    // campaign channels (cheap, group based) or when the game is already known to have more
    // than one campaign. A game with a single campaign would only burn watch time probing.
    private bool ShouldStartAllCampaignsOfGame(string gameName, string? gameSlug,
        IEnumerable<AbstractCampaign> thingsToWatch)
    {
        return CountCampaignsOfGame(thingsToWatch, gameName) > 1 ||
               _campaignChannelGroupsSource.HasSource(gameSlug);
    }

    private readonly Dictionary<string, DateTime> _discoveryGameChecks = new();
    private readonly Dictionary<string, DateTime> _campaignStartFailures = new();

    // game -> channel id -> last seeding attempt. Kept for a few hours so a game's channel
    // list is walked once instead of starting over from the most viewed channel every time.
    private readonly Dictionary<string, Dictionary<string, DateTime>> _seedAttemptedChannels = new();
    // game -> earliest time a new seeding attempt is allowed again
    private readonly Dictionary<string, DateTime> _seedRetryAfter = new();

    // Every campaign this account has seen during the run, including the ones that were
    // finished by watching them. Keeps their channels out of the seeding rotation.
    private readonly HashSet<string> _seenCampaignIds = new();

    private HashSet<string> CollectKnownCampaignIds(IEnumerable<AbstractCampaign> thingsToWatch)
    {
        return thingsToWatch
            .Concat(finishedCampaigns)
            .Select(campaign => campaign.Id)
            .Concat(_seenCampaignIds)
            .ToHashSet();
    }

    // game -> group key -> earliest time the group may be probed again. A publisher group
    // covers exactly one campaign, so one probe is enough to know whether it is new.
    private readonly Dictionary<string, Dictionary<string, DateTime>> _probedGroups = new();
    private static readonly TimeSpan GroupRetryInterval = TimeSpan.FromMinutes(60);

    // A group that shows no new campaign is almost always already completed, so it is left
    // alone for much longer instead of being probed again every hour.
    private static readonly TimeSpan GroupCompletedRetryInterval = TimeSpan.FromHours(12);

    private readonly CampaignChannelGroupsSource _campaignChannelGroupsSource = new();
    private readonly CampaignChannelStore _campaignChannelStore = new();
    private readonly SubRequiredCampaignStore _subRequiredCampaignStore = new();

    // game -> last time a channel that is not part of a publisher group was probed, so
    // campaigns missing from that page are still discovered.
    private readonly Dictionary<string, DateTime> _unlistedCampaignProbeAt = new();
    private static readonly TimeSpan UnlistedCampaignProbeInterval = TimeSpan.FromMinutes(60);

    // Names of the drops this account already earned, used to recognise publisher groups
    // whose campaign is completed.
    private HashSet<string> _earnedDropNames = new();
    private int _earnedDropNameCount = -1;

    private static readonly TimeSpan SeedChannelRetryInterval = TimeSpan.FromHours(3);

    // Channel login -> ids of the campaigns that channel is allowed to progress, learned
    // from the campaign channel lists (allow.channels). Twitch only reveals a campaign tied
    // to a channel once that channel has been watched, so this is what keeps seeding from
    // watching every channel of a team whose campaign is already known or already finished.
    private readonly Dictionary<string, HashSet<string>> _channelCampaigns =
        new(StringComparer.OrdinalIgnoreCase);

    private bool WasChannelRecentlyAttempted(string gameKey, string? channelId)
    {
        if (string.IsNullOrEmpty(channelId) ||
            !_seedAttemptedChannels.TryGetValue(gameKey, out var attempts) ||
            !attempts.TryGetValue(channelId, out var attemptedAt))
        {
            return false;
        }

        return DateTime.UtcNow - attemptedAt < SeedChannelRetryInterval;
    }

    private void MarkChannelAttempted(string gameKey, string? channelId)
    {
        if (string.IsNullOrEmpty(channelId))
        {
            return;
        }

        if (!_seedAttemptedChannels.TryGetValue(gameKey, out var attempts))
        {
            attempts = new Dictionary<string, DateTime>();
            _seedAttemptedChannels[gameKey] = attempts;
        }

        attempts[channelId] = DateTime.UtcNow;
    }

    private bool WasGroupRecentlyProbed(string gameKey, string groupKey)
    {
        return _probedGroups.TryGetValue(gameKey, out var groups) &&
               groups.TryGetValue(groupKey, out var retryAfter) &&
               DateTime.UtcNow < retryAfter;
    }

    // Earned drops keep the name of the campaign ("Team Alexdieci Launcher"), which matches
    // the publisher group, so a group whose drop was already earned can be skipped.
    private bool IsGroupAlreadyEarned(string? groupTitle)
    {
        var title = NormalizeName(groupTitle);

        if (title.Length < 8 || !title.StartsWith("team", StringComparison.Ordinal))
        {
            return false;
        }

        return GetEarnedDropNames().Any(name =>
            name.Length >= 8 && SameTeamName(title, name));
    }

    // The publisher group title and the name of the earned drop are not always identical,
    // e.g. the page groups "Team Spinky_r" while the reward is called "Team Spinky AR".
    public static bool SameTeamName(string first, string second)
    {
        var shorter = first.Length <= second.Length ? first : second;
        var longer = first.Length <= second.Length ? second : first;

        if (shorter.Length >= 8 && longer.StartsWith(shorter, StringComparison.Ordinal))
        {
            return true;
        }

        var commonPrefix = 0;

        while (commonPrefix < shorter.Length && shorter[commonPrefix] == longer[commonPrefix])
        {
            commonPrefix++;
        }

        return commonPrefix >= 8 && commonPrefix >= shorter.Length - 2;
    }

    private HashSet<string> GetEarnedDropNames()
    {
        var edges = BotUser.Inventory?.EarnedDropRewards?.Edges;
        var count = edges?.Count ?? 0;

        if (count != _earnedDropNameCount)
        {
            _earnedDropNames = (edges ?? new List<EarnedDropRewardEdge>())
                .Select(edge => NormalizeName(edge?.Node?.Item?.Name))
                .Where(name => name.Length > 0)
                .ToHashSet();

            _earnedDropNameCount = count;
        }

        return _earnedDropNames;
    }

    private static string NormalizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }

    private bool ShouldProbeUnlistedCampaign(string gameKey)
    {
        return !_unlistedCampaignProbeAt.TryGetValue(gameKey, out var probedAt) ||
               DateTime.UtcNow - probedAt >= UnlistedCampaignProbeInterval;
    }

    private void MarkUnlistedCampaignProbed(string gameKey)
    {
        _unlistedCampaignProbeAt[gameKey] = DateTime.UtcNow;
    }

    private void MarkGroupProbed(string gameKey, string? groupKey, TimeSpan retry)
    {
        if (string.IsNullOrEmpty(groupKey))
        {
            return;
        }

        if (!_probedGroups.TryGetValue(gameKey, out var groups))
        {
            groups = new Dictionary<string, DateTime>();
            _probedGroups[gameKey] = groups;
        }

        groups[groupKey] = DateTime.UtcNow + retry;
    }

    private List<User> SelectDirectoryCandidates(string gameKey, List<User> liveChannels,
        IEnumerable<string>? knownCampaignIds, int limit)
    {
        return liveChannels
            .Where(channel => !WasChannelRecentlyAttempted(gameKey, channel.Id))
            .Where(channel => knownCampaignIds is null ||
                              !IsChannelCoveredByKnownCampaigns(channel.Login, knownCampaignIds))
            .Take(limit)
            .ToList();
    }

    // One candidate per publisher group: a group is a single campaign, so watching one of its
    // channels tells whether that campaign is still missing.
    private List<User> SelectGroupCandidates(string gameKey, List<CampaignChannelGroup> groups,
        List<User> liveChannels, IEnumerable<string>? knownCampaignIds,
        Dictionary<string, string> groupOfChannel, int limit, DateTime groupEndsAt)
    {
        var liveByLogin = new Dictionary<string, User>(StringComparer.OrdinalIgnoreCase);

        foreach (var channel in liveChannels)
        {
            if (!string.IsNullOrEmpty(channel.Login))
            {
                liveByLogin.TryAdd(channel.Login, channel);
            }
        }

        var candidates = new List<User>();

        foreach (var group in groups)
        {
            var groupKey = string.IsNullOrEmpty(group.Title)
                ? string.Join(",", group.Channels)
                : group.Title;

            if (WasGroupRecentlyProbed(gameKey, groupKey))
            {
                continue;
            }

            if (knownCampaignIds is not null &&
                group.Channels.All(login => IsChannelCoveredByKnownCampaigns(login, knownCampaignIds)))
            {
                continue;
            }

            if (IsGroupAlreadyEarned(group.Title))
            {
                // Twitch does not reveal the campaign of a completed drop anymore, but the
                // earned rewards still name it. Persist that with the event end date so the
                // group is not probed again after a restart either.
                _campaignChannelStore.RememberGroup($"{gameKey}:{NormalizeName(group.Title)}",
                    group.Channels, groupEndsAt);
                MarkGroupProbed(gameKey, groupKey, GroupCompletedRetryInterval);
                continue;
            }

            var candidate = group.Channels
                .Select(login => liveByLogin.TryGetValue(login, out var channel) ? channel : null)
                .FirstOrDefault(channel =>
                    channel is not null && !WasChannelRecentlyAttempted(gameKey, channel.Id));

            if (candidate is null)
            {
                continue;
            }

            groupOfChannel[candidate.Id] = groupKey;
            candidates.Add(candidate);

            if (candidates.Count >= limit)
            {
                break;
            }
        }

        return candidates;
    }

    private void RememberCampaignChannels(AbstractCampaign campaign)
    {
        _seenCampaignIds.Add(campaign.Id);

        var channels = campaign.Allow?.Channels;

        if (channels is null || channels.Count == 0)
        {
            return;
        }

        foreach (var channel in channels)
        {
            if (string.IsNullOrEmpty(channel.Name))
            {
                continue;
            }

            if (!_channelCampaigns.TryGetValue(channel.Name, out var campaignIds))
            {
                campaignIds = new HashSet<string>();
                _channelCampaigns[channel.Name] = campaignIds;
            }

            campaignIds.Add(campaign.Id);
        }

        _campaignChannelStore.Remember(campaign);
    }

    // True when every campaign this channel runs is already known, meaning watching it
    // again cannot reveal a campaign that is not in the watch list yet.
    private bool IsChannelCoveredByKnownCampaigns(string? channelLogin, IEnumerable<string> knownCampaignIds)
    {
        if (string.IsNullOrEmpty(channelLogin))
        {
            return false;
        }

        if (!_channelCampaigns.TryGetValue(channelLogin, out var campaignIds) || campaignIds.Count == 0)
        {
            return false;
        }

        var known = knownCampaignIds as IReadOnlySet<string> ?? knownCampaignIds.ToHashSet();

        return campaignIds.All(known.Contains);
    }

    // Proactively look for new campaigns of favourite games that are not in the current watch
    // list yet (e.g. campaigns never watched on this account). Games are checked in the
    // configured priority order so a high priority game is never skipped in favour of a
    // lower priority one, and the time spent per call is capped.
    private async Task TryDiscoverNewCampaignsAsync(List<AbstractCampaign> thingsToWatch)
    {
        // A game can have several campaigns at once (Twitch splits e.g. one campaign per
        // streamer team), but they are picked up one after another: a new campaign of a game
        // is only looked for once the game has no campaign left to watch. Seeding ahead of
        // time just burns watch time on campaigns that are queued instead of finished.
        // Games that already have a campaign in progress are not searched for new ones, even
        // when that campaign cannot be farmed (subscription only or account link missing):
        // the probe would only reveal that same campaign again.
        var busyGames = thingsToWatch
            .Where(campaign => campaign.Game is not null)
            .Select(campaign => campaign.Game!.DisplayName ?? campaign.Game!.Name ?? string.Empty)
            .Concat((BotUser.Inventory?.DropCampaignsInProgress ?? new List<DropCampaign>())
                .Where(campaign => campaign.Game is not null)
                .Select(campaign => campaign.Game!.DisplayName ?? campaign.Game!.Name ?? string.Empty))
            .Where(gameName => !string.IsNullOrEmpty(gameName))
            .Select(gameName => gameName.ToLower())
            .ToHashSet();

        var knownCampaignIds = CollectKnownCampaignIds(thingsToWatch);

        var discoveryStartedAt = DateTime.UtcNow;

        foreach (var gameName in _gamesToCheck)
        {
            var gameKey = gameName.ToLower();

            if (busyGames.Contains(gameKey))
            {
                continue;
            }

            if (_discoveryGameChecks.TryGetValue(gameKey, out var lastCheck) &&
                (DateTime.UtcNow - lastCheck).TotalMinutes < 15)
            {
                continue;
            }

            // A recent seeding attempt for this game didn't register a campaign, give it a
            // rest before burning more watch time on it.
            if (_seedRetryAfter.TryGetValue(gameKey, out var retryAfter) && DateTime.UtcNow < retryAfter)
            {
                continue;
            }

            if ((DateTime.UtcNow - discoveryStartedAt).TotalMinutes >
                DiscoveryTimeBudgetMinutes)
            {
                break;
            }

            _discoveryGameChecks[gameKey] = DateTime.UtcNow;

            // A game that never showed more than one campaign is very likely a single
            // campaign game, one channel check is enough to notice a new one.
            var channelLimit = CountCampaignsOfGame(thingsToWatch, gameName) > 1 ? SeedChannelLimit : 1;
            var deadline = DateTime.UtcNow.AddMinutes(SeedTimeBudgetMinutes);
            var seededCampaign = await TrySeedCampaignForGameAsync(gameName, knownCampaignIds, deadline, channelLimit);

            if (seededCampaign is null)
            {
                continue;
            }

            if (thingsToWatch.All(campaign => campaign.Id != seededCampaign.Id))
            {
                thingsToWatch.Add(seededCampaign);
                // Keep the priority order: a campaign discovered for a favourite game must
                // be watched before campaigns of lower priority games.
                SortCampaignsByPriority(thingsToWatch);
            }

            // One new campaign is enough for this pass, go and watch it.
            return;
        }
    }

    // Twitch only reveals a campaign once one of its channels has been watched, so the
    // campaigns of a game are registered up front: before watching a game, every campaign
    // it currently offers is started, otherwise the remaining ones are only found once the
    // previous campaign is already finished (and can be missed entirely if the streams that
    // run them go offline in between).
    private async Task StartAllCampaignsOfGameAsync(string gameName, List<AbstractCampaign> thingsToWatch)
    {
        var gameKey = gameName.ToLower();
        var deadline = DateTime.UtcNow.AddMinutes(GameDiscoveryBudgetMinutes);
        var emptyRounds = 0;

        while (DateTime.UtcNow < deadline && emptyRounds < 2)
        {
            var knownCampaignIds = CollectKnownCampaignIds(thingsToWatch);
            var channelLimit = CountCampaignsOfGame(thingsToWatch, gameName) > 1
                ? SeedAllChannelLimit
                : SeedChannelLimit;
            var seededCampaign = await TrySeedCampaignForGameAsync(gameName, knownCampaignIds, deadline,
                channelLimit);

            if (seededCampaign is null)
            {
                emptyRounds++;
                continue;
            }

            emptyRounds = 0;

            if (thingsToWatch.All(campaign => campaign.Id != seededCampaign.Id))
            {
                thingsToWatch.Add(seededCampaign);
                SortCampaignsByPriority(thingsToWatch);
            }
        }

        if (thingsToWatch.Any(campaign => string.Equals(
                campaign.Game?.DisplayName ?? campaign.Game?.Name, gameName, StringComparison.OrdinalIgnoreCase)))
        {
            _seedRetryAfter.Remove(gameKey);
        }

        Logger.LogDebug("{gameName}: {count} campaign(s) queued", gameName,
            thingsToWatch.Count(campaign => string.Equals(
                campaign.Game?.DisplayName ?? campaign.Game?.Name, gameName, StringComparison.OrdinalIgnoreCase)));
    }

    private async Task<DropCurrentSession?> CheckDropCurrentSession(User broadcaster,
        AbstractCampaign campaign)
    {
        var dropCurrentSession = await BotUser.TwitchRepository.FetchCurrentSessionContextAsync(broadcaster);

        if (dropCurrentSession is null)
        {
            Logger.LogInformation("No drop current session found, skipping");
            return null;
        }

        if (string.IsNullOrEmpty(dropCurrentSession.DropId) ||
            dropCurrentSession.CurrentMinutesWatched == dropCurrentSession.RequiredMinutesWatched)
        {
            await BotUser.WatchManager.FakeWatchAsync(broadcaster, campaign.Game,
                BotSettings.CurrentValue.AttemptToWatch);
            dropCurrentSession = await BotUser.TwitchRepository.FetchCurrentSessionContextAsync(broadcaster);
        }

        return dropCurrentSession;
    }

    private async Task<DropsCampaign?> FetchCampaignProgress(User broadcaster, AbstractCampaign campaign)
    {
        try
        {
            var campaignsProgress = await BotUser.TwitchRepository.FetchDropCampaignsProgressAsync(broadcaster);
            return campaignsProgress.FirstOrDefault(x => x.Id == campaign.Id);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error fetching campaign progress");
            return null;
        }
    }

    private async Task<List<DropProgressInfo>> GetTwitchProgressListAsync(User broadcaster, AbstractCampaign campaign, DropsRewardGroup dropCurrentRewardGroup)
    {
        var list = new List<DropProgressInfo>();
        try
        {
            var campaignProgress = await FetchCampaignProgress(broadcaster, campaign);
            if (campaignProgress?.RewardGroups != null)
            {
                foreach (var group in campaignProgress.RewardGroups)
                {
                    list.Add(new DropProgressInfo
                    {
                        Name = group.Name,
                        CurrentProgress = group.Self?.CurrentMinutesWatched ?? 0,
                        RequiredProgress = group.ProgressCriteria?.Requirements?.MinutesWatched ?? 0,
                        IsClaimed = group.Self?.Status == "CLAIMED",
                        IsActive = group.Id == dropCurrentRewardGroup.Id,
                        ImageUrl = group.Rewards.FirstOrDefault()?.ThumbnailURL
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error getting Twitch progress list");
        }

        if (list.Count == 0)
        {
            list.Add(new DropProgressInfo
            {
                Name = dropCurrentRewardGroup.Name,
                CurrentProgress = dropCurrentRewardGroup.Self?.CurrentMinutesWatched ?? 0,
                RequiredProgress = dropCurrentRewardGroup.ProgressCriteria?.Requirements?.MinutesWatched ?? 0,
                IsClaimed = dropCurrentRewardGroup.Self?.Status == "CLAIMED",
                IsActive = true,
                ImageUrl = dropCurrentRewardGroup.Rewards.FirstOrDefault()?.ThumbnailURL
            });
        }
        return list;
    }

    private async Task<DropsRewardGroup?> CheckDropProgress(User broadcaster, AbstractCampaign campaign)
    {
        var campaignProgress = await FetchCampaignProgress(broadcaster, campaign);
        if (campaignProgress is null) return null;

        //Remove every drop where
        var filteredCampaignProgress = campaignProgress.RewardGroups
            .Where(x => x.Self != null && x.Self.CurrentMinutesWatched < x.ProgressCriteria.Requirements.MinutesWatched)
            .OrderBy(x => x.ProgressCriteria.Requirements.MinutesWatched).ToList();

        return filteredCampaignProgress.FirstOrDefault();
    }

    // Start a campaign that has no progress on this account yet: watch the broadcaster
    // briefly so Twitch registers the campaign, then re-check its progress.
    private async Task<DropsRewardGroup?> TryStartCampaignAsync(User broadcaster, AbstractCampaign campaign)
    {
        try
        {
            Logger.LogInformation(
                "Campaign {campaignName} has no progress yet - starting it by watching {broadcaster}...",
                campaign.Name, broadcaster.Login);

            for (var i = 0; i < 3; i++)
            {
                await BotUser.WatchManager.WatchStreamAsync(broadcaster, campaign.Game);
                await Task.Delay(TimeSpan.FromSeconds(35));
            }

            BotUser.WatchManager.Close();
            await Task.Delay(TimeSpan.FromSeconds(10));

            var rewardGroup = await CheckDropProgress(broadcaster, campaign);

            if (rewardGroup is null)
            {
                Logger.LogInformation(
                    "Campaign {campaignName} is still not registered on this account; will retry later",
                    campaign.Name);
            }

            return rewardGroup;
        }
        catch (System.Exception ex)
        {
            BotUser.WatchManager.Close();
            Logger.LogError(ex, "Failed to start campaign {campaignName}", campaign.Name);
            return null;
        }
    }


    private async Task WatchStreamAsync(User broadcaster, DropCurrentSession dropCurrentSession,
        AbstractCampaign campaign,
        int? minutes = null)
    {
        var stuckCounter = 0;
        var previousMinuteWatched = 0;
        var minuteWatched = dropCurrentSession.CurrentMinutesWatched;
        var requiredMinutesToWatch = dropCurrentSession.RequiredMinutesWatched;

        BotUser.CurrentMinutesWatched = minuteWatched;
        BotUser.RequiredMinutesWatched = requiredMinutesToWatch;

        while (minuteWatched <
               (minutes ?? requiredMinutesToWatch) ||
               dropCurrentSession.RequiredMinutesWatched == 0) // While all the drops are not claimed
        {
            try
            {
                await BotUser.WatchManager
                    .WatchStreamAsync(broadcaster, campaign.Game); // If not live, it will throw a 404 error    
            }
            catch (System.Exception ex)
            {
                Logger.LogError(ex, ex.Message);
                BotUser.WatchManager.Close();
                throw new StreamOffline();
            }

            try
            {
                var newDropCurrentSession =
                    await BotUser.TwitchRepository.FetchCurrentSessionContextAsync(broadcaster);

                if (newDropCurrentSession is null)
                {
                    Logger.LogInformation("Can't fetch new current drop session");
                }
                else
                {
                    dropCurrentSession = newDropCurrentSession;
                }

                BotUser.CurrentDropCurrentSession = dropCurrentSession;
                BotUser.CurrentMinutesWatched = dropCurrentSession.CurrentMinutesWatched;
                BotUser.RequiredMinutesWatched = dropCurrentSession.RequiredMinutesWatched;
            }
            catch (System.Exception ex)
            {
                Logger.LogError(ex, ex.Message);
            }

            minuteWatched = dropCurrentSession.CurrentMinutesWatched;

            if (previousMinuteWatched == minuteWatched)
            {
                stuckCounter++;
            }
            else
            {
                stuckCounter = 0;
            }

            if (stuckCounter >= 30)
            {
                BotUser.WatchManager.Close();
                await BotUser.WatchManager.WatchStreamAsync(broadcaster, campaign.Game);
                await Task.Delay(TimeSpan.FromSeconds(20), BotUser.CancellationTokenSource?.Token ?? System.Threading.CancellationToken.None);

                var newDropCurrentSession =
                    await BotUser.TwitchRepository.FetchCurrentSessionContextAsync(broadcaster);

                if (newDropCurrentSession is null)
                {
                    Logger.LogInformation("Can't fetch new current drop session after being stuck");
                }
                else
                {
                    dropCurrentSession = newDropCurrentSession;
                }
            }

            if (string.IsNullOrEmpty(dropCurrentSession.DropId))
            {
                if (requiredMinutesToWatch - previousMinuteWatched <= 2)
                {
                    break;
                }

                Logger.LogInformation("No drop current session found");
                //Check if the stream still alive

                var broadcasterData = BotUser.TwitchRepository.FetchStreamInformationAsync(broadcaster.Login);

                if (broadcasterData?.Result is null)
                {
                    throw new System.Exception("No broadcaster data found");
                }

                if (!broadcasterData.Result.IsLive())
                {
                    BotUser.WatchManager.Close();
                    throw new StreamOffline();
                }

                BotUser.WatchManager.Close();
                throw new CurrentDropSessionChanged();
            }

            previousMinuteWatched = minuteWatched;

            Logger.LogInformation(
                $"Waiting 20 seconds... {minuteWatched}/{requiredMinutesToWatch} minutes watched.");

            await Task.Delay(TimeSpan.FromSeconds(20), BotUser.CancellationTokenSource?.Token ?? System.Threading.CancellationToken.None);
        }

        BotUser.WatchManager.Close();
    }

    private async Task WatchStreamAsync(User broadcaster, DropsRewardGroup dropCurrentRewardGroup,
        AbstractCampaign campaign,
        int? minutes = null)
    {
        var stuckCounter = 0;
        var previousMinuteWatched = 0;
        var minuteWatched = dropCurrentRewardGroup.Self.CurrentMinutesWatched;
        var requiredMinutesToWatch = dropCurrentRewardGroup.ProgressCriteria.Requirements.MinutesWatched;

        BotUser.CurrentMinutesWatched = minuteWatched;
        BotUser.RequiredMinutesWatched = requiredMinutesToWatch;

        if (minuteWatched.HasValue && requiredMinutesToWatch.HasValue)
        {
            var uniqueKey = $"twitch-{BotUser.Login}-{campaign.Id}";
            var itemImage = dropCurrentRewardGroup.Rewards.FirstOrDefault()?.ThumbnailURL ?? campaign.Game?.BoxArtUrl ?? string.Empty;
            var dropsProgress = await GetTwitchProgressListAsync(broadcaster, campaign, dropCurrentRewardGroup);
            await NotificationService.SendOrUpdateProgressNotification(
                BotUser,
                campaign.Game?.DisplayName ?? campaign.Game?.Name ?? "Unknown Game",
                campaign.Name ?? "Unknown Campaign",
                itemImage,
                dropsProgress,
                uniqueKey
            );
        }

        while (minuteWatched <= requiredMinutesToWatch)
        {
            try
            {
                await BotUser.WatchManager
                    .WatchStreamAsync(broadcaster, campaign.Game); // If not live, it will throw a 404 error    
            }
            catch (System.Exception ex)
            {
                Logger.LogError(ex, ex.Message);
                BotUser.WatchManager.Close();
                throw new StreamOffline();
            }

            try
            {
                var newDropCurrentSession = await CheckDropProgress(broadcaster, campaign);

                if (newDropCurrentSession is null)
                {
                    Logger.LogInformation("No more campaign progress found");
                    break;
                }
                else
                {
                    dropCurrentRewardGroup = newDropCurrentSession;
                }

                // BotUser.CurrentDropCurrentSession = dropCurrentSession;
            }
            catch (System.Exception ex)
            {
                Logger.LogError(ex, ex.Message);
            }

            minuteWatched = dropCurrentRewardGroup.Self.CurrentMinutesWatched;
            BotUser.CurrentMinutesWatched = minuteWatched;
            BotUser.RequiredMinutesWatched = dropCurrentRewardGroup.ProgressCriteria.Requirements.MinutesWatched;

            if (previousMinuteWatched == minuteWatched)
            {
                stuckCounter++;
            }
            else
            {
                stuckCounter = 0;
            }

            if (stuckCounter >= 10)
            {
                BotUser.WatchManager.Close();
                await BotUser.WatchManager.WatchStreamAsync(broadcaster, campaign.Game);
                await Task.Delay(TimeSpan.FromSeconds(20), BotUser.CancellationTokenSource?.Token ?? System.Threading.CancellationToken.None);

                var newDropCurrentSession = await CheckDropProgress(broadcaster, campaign);

                if (newDropCurrentSession is null)
                {
                    Logger.LogInformation("No more campaign progress found after being stuck");
                }
                else
                {
                    dropCurrentRewardGroup = newDropCurrentSession;
                }
            }

            if (string.IsNullOrEmpty(dropCurrentRewardGroup.Id))
            {
                if (requiredMinutesToWatch - previousMinuteWatched <= 2)
                {
                    break;
                }

                Logger.LogInformation("No drop current session found");
                //Check if the stream still alive

                var broadcasterData = BotUser.TwitchRepository.FetchStreamInformationAsync(broadcaster.Login);

                if (broadcasterData?.Result is null)
                {
                    throw new System.Exception("No broadcaster data found");
                }

                if (!broadcasterData.Result.IsLive())
                {
                    BotUser.WatchManager.Close();
                    throw new StreamOffline();
                }

                BotUser.WatchManager.Close();
                throw new CurrentDropSessionChanged();
            }

            if (minuteWatched is null)
            {
                Logger.LogError("Minute watched is null");
                BotUser.WatchManager.Close();
                throw new System.Exception("Minute watched is null");
            }

            previousMinuteWatched = minuteWatched.Value;

            Logger.LogInformation(
                $"Waiting 60 seconds... {minuteWatched}/{requiredMinutesToWatch} minutes watched.");

            if (requiredMinutesToWatch.HasValue)
            {
                var uniqueKey = $"twitch-{BotUser.Login}-{campaign.Id}";
                var itemImage = dropCurrentRewardGroup.Rewards.FirstOrDefault()?.ThumbnailURL ?? campaign.Game?.BoxArtUrl ?? string.Empty;
                var dropsProgress = await GetTwitchProgressListAsync(broadcaster, campaign, dropCurrentRewardGroup);
                await NotificationService.SendOrUpdateProgressNotification(
                    BotUser,
                    campaign.Game?.DisplayName ?? campaign.Game?.Name ?? "Unknown Game",
                    campaign.Name ?? "Unknown Campaign",
                    itemImage,
                    dropsProgress,
                    uniqueKey
                );
            }

            await Task.Delay(TimeSpan.FromSeconds(60), BotUser.CancellationTokenSource?.Token ?? System.Threading.CancellationToken.None);
        }

        BotUser.WatchManager.Close();
    }

    private async Task<(AbstractCampaign? campaign, User? broadcaster)> SelectBroadcasterAsync(
        List<AbstractCampaign> campaigns, Inventory inventory)
    {
        User? broadcaster = null;

        if (TwitchSettings.AvoidCampaign.Count > 0)
        {
            /*campaigns.RemoveAll(x =>
                TwitchSettings.AvoidCampaign.Contains(x.Game?.DisplayName ?? x.Game?.Name,
                    StringComparer.OrdinalIgnoreCase));
            */
            campaigns.RemoveAll(x =>
                TwitchSettings.AvoidCampaign.Contains(x.Name,
                    StringComparer.OrdinalIgnoreCase));
        }

        foreach (var campaign in campaigns.ToList())
        {
            if (campaign.Game is null)
            {
                Logger.LogInformation("Skipping campaign {campaign.Name} because game is null.", campaign.Name);
                continue;
            }

            Logger.LogInformation("Checking {campaignGameDisplayName} ({campaignName})...", campaign.Game.DisplayName,
                campaign.Name);

            if (finishedCampaigns.Contains(campaign))
            {
                Logger.LogInformation("Campaign {campaign.Name} already completed from local list, skipping",
                    campaign.Name);
                campaigns.Remove(campaign);
                continue;
            }

            var tempDropCampaign = await BotUser.TwitchRepository.FetchTimeBasedDropsAsync(campaign.Id);

            if (tempDropCampaign is not null)
            {
                campaign.TimeBasedDrops = tempDropCampaign.TimeBasedDrops;
                campaign.Game = tempDropCampaign.Game;
                campaign.Allow = tempDropCampaign.Allow;
                RememberCampaignChannels(campaign);
            }

            if (campaign.TimeBasedDrops.Count == 0)
            {
                Logger.LogInformation("No time based drops available for this campaign ({campaign.Name}), skipping",
                    campaign.Name);
                campaigns.Remove(campaign);
                continue;
            }

            try
            {
                var isCompleted = await campaign.IsCompleted(inventory, BotUser.TwitchRepository);
                if (isCompleted)
                {
                    Logger.LogInformation("Campaign {campaign.Name} already completed, skipping", campaign.Name);
                    finishedCampaigns.Add(campaign);
                    campaigns.Remove(campaign);
                    continue;
                }
            }
            catch (System.Exception e)
            {
                Logger.LogError(e, e.Message);
            }

            // Todo: check if we got enough time
            var inProgressCampaign = inventory?.DropCampaignsInProgress?.FirstOrDefault(x => x.Id == campaign.Id);
            var activeDrop = inProgressCampaign?.TimeBasedDrops?.FirstOrDefault(x => (x.Self?.CurrentMinutesWatched ?? 0) < x.RequiredMinutesWatched) 
                             ?? campaign.TimeBasedDrops.FirstOrDefault();

            if (activeDrop != null && campaign.EndAt.HasValue)
            {
                var minutesLeft = (campaign.EndAt.Value - DateTime.UtcNow).TotalMinutes;
                var currentWatched = activeDrop.Self?.CurrentMinutesWatched ?? 0;
                
                if (minutesLeft < (activeDrop.RequiredMinutesWatched - currentWatched))
                {
                    Logger.LogInformation("Not enough time to watch this campaign ({campaign.Name}), skipping",
                        campaign.Name);
                    finishedCampaigns.Add(campaign);
                    campaigns.Remove(campaign);
                    continue;
                }
            }

            if (campaign is DropCampaign dropCampaign)
            {
                if (!dropCampaign.TimeBasedDrops.Any())
                {
                    Logger.LogInformation(
                        "No time based drops found for this campaign ({dropCampaign.Name}), skipping.",
                        dropCampaign.Name);
                    campaigns.Remove(campaign);
                    continue;
                }
            }

            var channels = campaign.Allow?.Channels;
            

            if (channels is not null && channels.Count < 250)
            {
                var channelGroups = channels.Select(x => x.Name).Chunk(10).ToList();

                foreach (var channelGroup in channelGroups)
                {
                    var tempBroadcasters = await BotUser.TwitchRepository.FetchStreamInformationAsync(channelGroup);

                    if (tempBroadcasters is null)
                    {
                        continue;
                    }

                    // from tempBroadcasters, select the first one that is live and that have the right game
                    var tempBroadcaster = tempBroadcasters.FirstOrDefault(tempBroadcaster =>
                        tempBroadcaster.IsLive() && tempBroadcaster.BroadcastSettings.Game?.Id != null &&
                        (campaign.Game.DisplayName == "Special Events" ||
                         tempBroadcaster.BroadcastSettings.Game.Id == campaign.Game.Id));

                    if (tempBroadcaster is null)
                    {
                        if (channelGroup == channelGroups.Last())
                        {
                            if (_botSettings.CurrentValue.TwitchSettings.ForceTryWithTags)
                            {
                                Logger.LogInformation(
                                    "No live broadcaster found in this group of channels. Forcing with stream tags");
                            }
                            else
                            {
                                Logger.LogInformation(
                                    "No live broadcaster found in this group of channels. ({currentGroup}/{channelGroups.Count})",
                                    (channelGroups.IndexOf(channelGroup) + 1), channelGroups.Count);
                                return (campaign, tempBroadcaster);
                            }
                        }
                        else
                        {
                            Logger.LogInformation(
                                "No live broadcaster found in this group of channels. trying next group... ({currentGroup}/{channelGroups.Count})",
                                (channelGroups.IndexOf(channelGroup) + 1), channelGroups.Count);
                            await Task.Delay(TimeSpan.FromSeconds(2));
                        }

                        continue;
                    }

                    broadcaster = tempBroadcaster;
                    return (campaign, broadcaster);
                }
            }

            // Search for channel that potentially have the drops
            var game = await BotUser.TwitchRepository.FetchDirectoryPageGameAsync(campaign.Game.Slug,
                campaign is DropCampaign);

            if (game is null)
            {
                Logger.LogInformation("No game found for slug {campaign.Game.Slug}.", campaign.Game.Slug);
                continue;
            }

            // Sort the channels by viewers count
            game.Streams.Edges = game.Streams.Edges.OrderByDescending(x => x.Node.ViewersCount).ToList();

            // The directory's DROPS_ENABLED filter is not campaign-specific, so prefer the
            // streamers that actually list this campaign for the account.
            if (campaign is DropCampaign)
            {
                User? fallbackBroadcaster = null;

                foreach (var candidate in game.Streams.Edges)
                {
                    var candidateBroadcaster = candidate.Node?.Broadcaster;

                    if (candidateBroadcaster is null)
                    {
                        continue;
                    }

                    fallbackBroadcaster ??= candidateBroadcaster;

                    var availableDrops =
                        await BotUser.TwitchRepository.FetchAvailableDropsAsync(candidateBroadcaster.Id);

                    if (availableDrops is null || availableDrops.Count == 0)
                    {
                        continue;
                    }

                    if (availableDrops.Any(drop => drop.Id == campaign.Id))
                    {
                        return (campaign, candidateBroadcaster);
                    }
                }

                // Campaigns tied to a connected account are not exposed by the drops
                // highlight service, so fall back to the biggest drops enabled stream of
                // the category instead of skipping the campaign entirely.
                if (fallbackBroadcaster is not null)
                {
                    Logger.LogInformation(
                        "Campaign {campaignName} is not listed by the drops highlight service, using {broadcaster}",
                        campaign.Name, fallbackBroadcaster.Login);

                    return (campaign, fallbackBroadcaster);
                }

                Logger.LogInformation(
                    "No streamer currently offers campaign {campaignName}, skipping",
                    campaign.Name);

                return (campaign, null);
            }

            var edge = game.Streams.Edges.FirstOrDefault();
            if (edge != null)
            {
                broadcaster = edge.Node.Broadcaster;
            }

            return (campaign, broadcaster);
        }

        return (null, null);
    }

    private async Task CheckForClaim(Inventory? inventory)
    {
        var plan = InventoryClaimPlanner.Create(inventory);

        if (plan.SkippedDropCount > 0)
        {
            Logger.LogWarning(
                "Skipped {count} time based drop(s) with missing claim state while checking claims",
                plan.SkippedDropCount);
        }

        // For every timebased drop, check if it is claimed
        foreach (var claimableDrop in plan.Drops)
        {
            var dropCampaignInProgress = claimableDrop.Campaign;
            var timeBasedDrop = claimableDrop.Drop;
            var dropSelf = timeBasedDrop.Self;

            if (dropSelf is null)
            {
                continue;
            }

            var benefit = timeBasedDrop.BenefitEdges?.FirstOrDefault()?.Benefit;
            var itemName = benefit?.Name ?? timeBasedDrop.Name ?? "Unknown item";
            var itemImage = benefit?.ImageAssetURL ?? dropCampaignInProgress.Game?.BoxArtUrl ?? string.Empty;

            try
            {
                var claimed = await BotUser.TwitchRepository.ClaimDropAsync(dropSelf.DropInstanceID);
                if (claimed)
                {
                    dropSelf.IsClaimed = true;
                    var isLastDrop = dropCampaignInProgress.TimeBasedDrops
                        ?.Where(d => d is not null)
                        .All(d => d!.Self?.IsClaimed == true) ?? false;
                    var gameName = dropCampaignInProgress.Game?.DisplayName ?? dropCampaignInProgress.Game?.Name ?? "Unknown Game";
                    var uniqueKey = $"twitch-{BotUser.Login}-{dropCampaignInProgress.Id}";
                    await NotificationService.SendClaimNotification(BotUser, gameName, dropCampaignInProgress.Name, itemName, itemImage, uniqueKey, isLastDrop: isLastDrop);
                }
            }
            catch (Exception e)
            {
                Logger.LogError(e, $"Failed to claim drop {itemName} for campaign {dropCampaignInProgress.Name}.");
                var message = $"Can't claim {itemName} for the campaign {dropCampaignInProgress.Name}. Twitch API error or account not linked.";
                await NotifyError("CLAIM ERROR", message, itemImage);
            }
            finally
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
            }
        }

        foreach (var earnedDropReward in plan.EarnedRewards)
        {
            var rewardId = earnedDropReward.Id;
            var item = earnedDropReward.Item;
            var campaign = earnedDropReward.Campaign;

            if (string.IsNullOrEmpty(rewardId) || item is null || campaign is null)
            {
                Logger.LogDebug("Skipping earned reward with missing id, item or campaign");
                continue;
            }

            if (_failedRewardCodeModals.TryGetValue(rewardId, out var failedTime))
            {
                if (DateTime.UtcNow - failedTime < TimeSpan.FromHours(8))
                {
                    continue;
                }
                _failedRewardCodeModals.Remove(rewardId);
            }

            if (item.DistributionType != DistributionType.CODE)
            {
                continue;
            }

            try
            {
                var rewardCampaignCode = await BotUser.TwitchRepository.RewardCodeModal(campaign.Id, rewardId);
                Logger.LogInformation("Code {Code} rewarded for {ItemName}", rewardCampaignCode.Value, item.Name);

                var gameName = campaign.Game?.DisplayName ?? campaign.Game?.Name ?? "Unknown Game";
                var itemName = item.Name ?? "Unknown Item";
                var itemImage = item.ThumbnailURL ?? campaign.Game?.BoxArtUrl ?? string.Empty;
                var uniqueKey = $"twitch-{BotUser.Login}-{campaign.Id}";
                await NotificationService.SendClaimNotification(BotUser, gameName, campaign.Name ?? "Unknown Campaign", itemName, itemImage, uniqueKey, rewardCampaignCode.Value);
            }
            catch (Exception e)
            {
                _failedRewardCodeModals[rewardId] = DateTime.UtcNow;
                var itemName = item.Name ?? "Unknown Item";
                var itemImage = item.ThumbnailURL ?? campaign.Game?.BoxArtUrl ?? string.Empty;
                Logger.LogError(e, $"Failed to fetch reward code for {itemName}. Skipping for 8 hours.");
                var message = $"Can't fetch reward code for {itemName}. Twitch API error. Claim skipped for 8 hours.";
                await NotifyError("CLAIM ERROR", message, itemImage);
            }
            finally
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }
    }
}
