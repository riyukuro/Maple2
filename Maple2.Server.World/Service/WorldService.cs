using Grpc.Core;
using Maple2.Server.World.Containers;
using Microsoft.Extensions.Caching.Memory;
using Serilog;

namespace Maple2.Server.World.Service;

public partial class WorldService : World.WorldBase {
    private readonly ChannelClientLookup channelClients;
    private readonly WorldServer worldServer;
    private readonly PlayerInfoLookup playerLookup;
    private readonly GuildLookup guildLookup;
    private readonly PartyLookup partyLookup;
    private readonly ClubLookup clubLookup;
    private readonly PartySearchLookup partySearchLookup;
    private readonly GroupChatLookup groupChatLookup;
    private readonly BlackMarketLookup blackMarketLookup;
    private readonly GlobalPortalLookup globalPortalLookup;
    private readonly WorldBossLookup worldBossLookup;
    private readonly FieldWarLookup fieldWarLookup;
    private readonly PlayerConfigLookUp playerConfigLookUp;
    private readonly PvpLookup pvpLookup;
    private readonly GuildVsGameLookup guildVsGameLookup;
    private readonly GuildPvpLookup guildPvpLookup;
    private readonly WorldChampionLookup worldChampionLookup;
    private readonly ILogger logger = Log.Logger.ForContext<WorldService>();

    public WorldService(
        IMemoryCache tokenCache, WorldServer worldServer, ChannelClientLookup channelClients,
        PlayerInfoLookup playerLookup, GuildLookup guildLookup, PartyLookup partyLookup,
        PartySearchLookup partySearchLookup, GroupChatLookup groupChatLookup, BlackMarketLookup blackMarketLookup,
        ClubLookup clubLookup, GlobalPortalLookup globalPortalLookup, WorldBossLookup worldBossLookup, PlayerConfigLookUp playerConfigLookUp,
        PvpLookup pvpLookup, FieldWarLookup fieldWarLookup, GuildVsGameLookup guildVsGameLookup,
        GuildPvpLookup guildPvpLookup, WorldChampionLookup worldChampionLookup
        ) {
        this.worldChampionLookup = worldChampionLookup;
        this.tokenCache = tokenCache;
        this.worldServer = worldServer;
        this.channelClients = channelClients;
        this.playerLookup = playerLookup;
        this.guildLookup = guildLookup;
        this.partyLookup = partyLookup;
        this.partySearchLookup = partySearchLookup;
        this.groupChatLookup = groupChatLookup;
        this.clubLookup = clubLookup;
        this.blackMarketLookup = blackMarketLookup;
        this.globalPortalLookup = globalPortalLookup;
        this.worldBossLookup = worldBossLookup;
        this.playerConfigLookUp = playerConfigLookUp;
        this.pvpLookup = pvpLookup;
        this.fieldWarLookup = fieldWarLookup;
        this.guildVsGameLookup = guildVsGameLookup;
        this.guildPvpLookup = guildPvpLookup;
    }

    // Whether a request handed to a player's channel did not reach the player: the channel has no session for it any more
    // (NotFound), or it is down or did not answer in time. The caller then gets the answer for an offline player.
    private bool NotReached(RpcException ex, int channel, long characterId) {
        switch (ex.StatusCode) {
            case StatusCode.NotFound:
                logger.Information("{CharacterId} not found...", characterId);
                return true;
            case StatusCode.Unavailable or StatusCode.DeadlineExceeded:
                logger.Warning("Channel {Channel} did not answer for {CharacterId}: {Status}", channel, characterId, ex.StatusCode);
                return true;
            default:
                return false;
        }
    }

    public override Task<ChannelsResponse> Channels(ChannelsRequest request, ServerCallContext context) {
        var response = new ChannelsResponse();
        var channels = channelClients.Keys.ToHashSet();
        response.Channels.AddRange(channels);
        List<short> playerChannels = playerLookup.GetOnlinePlayerInfos().Select(player => player.Channel).ToList();
        response.Online = OnlineOn(playerChannels, channels);
        response.Players = EveryoneOnline(playerChannels);
        response.ChannelOnline.AddRange(OnlinePerChannel(playerChannels, response.Channels));
        if (!worldServer.RatesAreOne) {
            response.Rates = worldServer.RatesReplay();
        }
        return Task.FromResult(response);
    }

    // The characters on each of the channels, in their order (ChannelsResponse.channel_online).
    internal static IEnumerable<int> OnlinePerChannel(IEnumerable<short> playerChannels, IEnumerable<int> channels) {
        Dictionary<int, int> counts = playerChannels.GroupBy(channel => (int) channel).ToDictionary(group => group.Key, group => group.Count());
        return channels.Select(channel => counts.GetValueOrDefault(channel)).ToList();
    }

    // Every character online, on whatever channel; an offline one's is -1 (ChannelsResponse.players).
    internal static int EveryoneOnline(IEnumerable<short> playerChannels) => playerChannels.Count(channel => channel >= 0);

    // The traffic is the online characters over the listed channels' capacity, so only the characters on a listed
    // channel count: one on an instanced-content or inactive channel, which is not listed, does not.
    internal static int OnlineOn(IEnumerable<short> playerChannels, IReadOnlySet<int> channels) {
        return playerChannels.Count(channel => channels.Contains(channel));
    }
}
