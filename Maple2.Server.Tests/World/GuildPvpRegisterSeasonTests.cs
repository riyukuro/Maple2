using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using ChannelGuildRequest = Maple2.Server.Channel.Service.GuildRequest;
using ChannelGuildResponse = Maple2.Server.Channel.Service.GuildResponse;

namespace Maple2.Server.Tests.World;

// The World's guild championship registration (Guild Pvp 1, WorldService.GuildPvpRegister): the event schedule being
// open is not enough, the guild season table must hold now too (the client registers only in a current season,
// uiguilddialog.cpp OnRegistPVP, CGuildInfo::UpdateSeason). A client that skips its own check is refused by the server.
public class GuildPvpRegisterSeasonTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int ChannelId = 1;

    private sealed class FakeChannel : ChannelClient {
        public override ChannelGuildResponse Guild(ChannelGuildRequest request, CallOptions options) => new();
    }

    private TestGameSession test = null!;
    private PlayerInfoLookup playerLookup = null!;
    private GuildLookup lookup = null!;
    private ChannelClientLookup channels = null!;
    private Guild guild = null!;
    private long master;

    private static void AddChannel(ChannelClientLookup channels, int id, ChannelClient client) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object entry = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!;
        entries[id] = entry;
    }

    // A world with one stored guild of one offline master and the given guild season rows, the event schedule open.
    private WorldService NewWorld(params SeasonDataTable.Entry[] guildSeasons) {
        test = new TestGameSession();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        Dictionary<int, SeasonDataTable.Entry> none = [];
        test.SetTable(new SeasonDataTable(none, none, none, guildSeasons.ToDictionary(season => season.Id), none, none, none, none, none));
        master = test.CharacterId;
        channels = new ChannelClientLookup();
        AddChannel(channels, ChannelId, new FakeChannel());
        playerLookup = new PlayerInfoLookup(test.Storage, channels);
        var info = new PlayerInfo(new CharacterInfo(master + 100, master, "Master", "", "", Gender.Male, Job.Newbie, 20), "",
            new AchievementInfo(), []) { Channel = ChannelId };
        var cache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(playerLookup)!;
        cache[master] = info;
        lookup = new GuildLookup(test.Storage, test.TableMetadata, test.ItemMetadata, test.ServerTableMetadata, channels, playerLookup);
        using (GameStorage.Request db = test.Storage.Context()) {
            guild = db.CreateGuild("Home", master) ?? throw new InvalidOperationException("guild row not created");
        }
        guild.Members.Clear();
        guild.Members[master] = new GuildMember { GuildId = guild.Id, Info = info, Rank = 0, JoinTime = 1000 };
        var manager = new GuildManager(guild) {
            GameStorage = test.Storage,
            ChannelClients = channels,
            TableMetadata = test.TableMetadata,
            ItemMetadata = test.ItemMetadata,
            ServerTableMetadata = test.ServerTableMetadata,
        };
        var guilds = (ConcurrentDictionary<long, GuildManager>) typeof(GuildLookup).GetField("guilds", Any)!.GetValue(lookup)!;
        guilds[guild.Id] = manager;
        var pvp = new GuildPvpLookup((matchId, a, b) => (MigrationError.ok, ChannelId, 64000001, 55), (id, notice) => { },
            () => true, () => 0, TimeSpan.FromMinutes(1));
        return new WorldService(null!, null!, channels, playerLookup, lookup, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, pvp, null!);
    }

    [TearDown]
    public void TearDown() {
        lookup.Dispose();
        playerLookup.Dispose();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
    }

    private GuildResponse Register(WorldService world) {
        var request = new GuildRequest { RequestorId = master, PvpRegister = new GuildRequest.Types.PvpRegister { GuildId = guild.Id } };
        return world.Guild(request, null!).GetAwaiter().GetResult();
    }

    // No guild season holds now (the played client's table ended): refused as outside the championship time, with the
    // schedule open.
    [Test]
    public void NoCurrentSeason_IsRefusedAsNotVsGameTime() {
        DateTime now = DateTime.Now;
        WorldService world = NewWorld(new SeasonDataTable.Entry(7, now.AddYears(-9), now.AddYears(-9).AddDays(40), []));
        Assert.That(Register(world).Error, Is.EqualTo((int) GuildError.s_guild_err_isNotVsGameTime));
    }

    [Test]
    public void NoSeasonRows_IsRefusedAsNotVsGameTime() {
        WorldService world = NewWorld();
        Assert.That(Register(world).Error, Is.EqualTo((int) GuildError.s_guild_err_isNotVsGameTime));
    }

    // A season holding now passes the season check: the next check (too few members online) answers instead.
    [Test]
    public void CurrentSeason_GoesOnToTheOnlineCheck() {
        DateTime now = DateTime.Now;
        WorldService world = NewWorld(new SeasonDataTable.Entry(9, now.AddDays(-1), now.AddDays(1), []));
        GuildResponse response = Register(world);
        Assert.That(response.Error, Is.EqualTo((int) GuildError.s_guild_err_requireOnlineUserCount));
        Assert.That(response.ErrorArg, Is.EqualTo(WorldService.GuildPvpMinOnline));
    }

    // A guild that disbands with a guild vs game ticket gives it back: the next guild to register is not matched with
    // a guild that is gone.
    [Test]
    public void Disband_TakesTheVsGameTicketBack() {
        WorldService world = NewWorld();
        List<long> matched = [];
        using var vsGame = new GuildVsGameLookup((matchId, blue, red) => {
            matched.AddRange([blue, red]);
            return (MigrationError.ok, ChannelId, 66200001, 30 + matchId);
        }, (_, _) => { }, () => true, () => 1000);
        typeof(WorldService).GetField("guildVsGameLookup", Any)!.SetValue(world, vsGame);
        Assert.That(vsGame.Register(guild.Id), Is.EqualTo(GuildError.none));

        GuildResponse answer = world.Guild(new GuildRequest {
            RequestorId = master,
            Disband = new GuildRequest.Types.Disband { GuildId = guild.Id },
        }, null!).GetAwaiter().GetResult();
        vsGame.Register(guild.Id + 1);
        vsGame.LastStep.Wait();

        Assert.Multiple(() => {
            Assert.That(answer.Error, Is.Zero);
            Assert.That(matched, Is.Empty);
            Assert.That(vsGame.IsWaiting(guild.Id + 1), Is.True);
        });
    }

    [Test]
    public void SeasonError_IsNoneInASeasonOnly() {
        DateTime now = new(2026, 12, 9, 15, 0, 0);
        var seasons = new Dictionary<int, SeasonDataTable.Entry> { [7] = new(7, now.AddDays(-1), now.AddDays(1), []) };
        Assert.Multiple(() => {
            Assert.That(GuildPvp.SeasonError(seasons, now), Is.EqualTo(GuildError.none));
            Assert.That(GuildPvp.SeasonError(seasons, now.AddDays(2)), Is.EqualTo(GuildError.s_guild_err_isNotVsGameTime));
            Assert.That(GuildPvp.SeasonError(new Dictionary<int, SeasonDataTable.Entry>(), now), Is.EqualTo(GuildError.s_guild_err_isNotVsGameTime));
        });
    }
}
