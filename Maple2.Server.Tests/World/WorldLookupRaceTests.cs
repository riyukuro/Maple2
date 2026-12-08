using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using ChannelsUpdateRequest = Maple2.Server.Channel.Service.ChannelsUpdateRequest;
using ChannelsUpdateResponse = Maple2.Server.Channel.Service.ChannelsUpdateResponse;
using Club = Maple2.Model.Game.Club.Club;
using WorldClubManager = Maple2.Server.World.Containers.ClubManager;
using WorldGuildManager = Maple2.Server.World.Containers.GuildManager;

namespace Maple2.Server.Tests.World;

// The World server's lookups read a player, guild or club from the database on its first use and keep it. Two
// first uses at once both read it; the one that did not keep its copy answered "not found" (a dropped player
// update, s_guild_err_null_guild, s_club_err_null_club). And a channel that goes down tells the other channels,
// one by one: another channel down at the same time ended the loop and the monitor before the rest were told.
public class WorldLookupRaceTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Threads = 8;
    private const int Rounds = 10;

    private static PlayerInfo Info(long characterId, string name) {
        return new PlayerInfo(new CharacterInfo(characterId + 100, characterId, name, "", "", Gender.Male, Job.Newbie, 20), "",
            new AchievementInfo(), []);
    }

    private static T Field<T>(object owner, string name) => (T) owner.GetType().GetField(name, Any)!.GetValue(owner)!;

    // The calls start together, each on a thread of its own.
    private static T[] AllAtOnce<T>(Func<T> call) {
        using var start = new Barrier(Threads);
        Task<T>[] tasks = Enumerable.Range(0, Threads)
            .Select(_ => Task.Factory.StartNew(() => {
                start.SignalAndWait();
                return call();
            }, TaskCreationOptions.LongRunning))
            .ToArray();
        Task.WaitAll(tasks);
        return tasks.Select(task => task.Result).ToArray();
    }

    private static void AssertAllFoundOne<T>((bool Found, T? Value)[] results) where T : class {
        Assert.That(results.Select(result => result.Found), Is.All.True);
        Assert.That(results.Select(result => result.Value).Distinct().Count(), Is.EqualTo(1));
    }

    [Test]
    public void PlayerInfo_FirstLookupsAtOnceAllFindThePlayer() {
        var test = new TestGameSession();
        test.Start();
        using var lookup = new PlayerInfoLookup(test.Storage, new ChannelClientLookup());
        var cache = Field<ConcurrentDictionary<long, PlayerInfo>>(lookup, "cache");
        Assume.That(lookup.TryGet(test.CharacterId, out _), Is.True);

        for (int round = 0; round < Rounds; round++) {
            cache.Clear();
            AssertAllFoundOne(AllAtOnce(() => (lookup.TryGet(test.CharacterId, out PlayerInfo? info), info)));
        }
    }

    [Test]
    public void Club_FirstLookupsAtOnceAllFindTheClub() {
        var test = new TestGameSession();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        var channels = new ChannelClientLookup();
        using var players = new PlayerInfoLookup(test.Storage, channels);
        var cache = Field<ConcurrentDictionary<long, PlayerInfo>>(players, "cache");
        long leader = test.CharacterId, second = test.CharacterId + 500;
        cache[leader] = Info(leader, "Leader");
        cache[second] = Info(second, "Second");
        Club? club;
        using (GameStorage.Request db = test.Storage.Context()) {
            club = db.CreateClub(players, "Club", leader, [cache[leader], cache[second]]);
        }
        Assume.That(club, Is.Not.Null);
        var lookup = new ClubLookup(channels, players, test.Storage, null!);
        var clubs = Field<ConcurrentDictionary<long, WorldClubManager>>(lookup, "clubs");

        for (int round = 0; round < Rounds; round++) {
            clubs.Clear();
            AssertAllFoundOne(AllAtOnce(() => (lookup.TryGet(club!.Id, out WorldClubManager? manager), manager)));
        }
    }

    [Test]
    public void Guild_FirstLookupsAtOnceAllFindTheGuild() {
        var test = new TestGameSession();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        var channels = new ChannelClientLookup();
        using var players = new PlayerInfoLookup(test.Storage, channels);
        var cache = Field<ConcurrentDictionary<long, PlayerInfo>>(players, "cache");
        long leader = test.CharacterId;
        cache[leader] = Info(leader, "Leader");
        var property = (GuildTable.Property) RuntimeHelpers.GetUninitializedObject(typeof(GuildTable.Property));
        property = property with { Level = 1, Capacity = 10 };
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property> { [1] = property }));
        Dictionary<int, SeasonDataTable.Entry> none = [];
        test.SetTable(new SeasonDataTable(none, none, none, none, none, none, none, none, none));
        Guild? guild;
        using (GameStorage.Request db = test.Storage.Context()) {
            guild = db.CreateGuild("Guild", leader);
        }
        Assume.That(guild, Is.Not.Null);
        var lookup = new GuildLookup(test.Storage, test.TableMetadata, test.ItemMetadata, test.ServerTableMetadata, channels, players);
        var guilds = Field<ConcurrentDictionary<long, WorldGuildManager>>(lookup, "guilds");

        for (int round = 0; round < Rounds; round++) {
            guilds.Clear();
            AssertAllFoundOne(AllAtOnce(() => (lookup.TryGet(guild!.Id, out WorldGuildManager? manager), manager)));
        }
    }

    private sealed class FakeChannel : ChannelClient {
        public bool Down;
        public int Players;
        public int Lists;

        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) {
            if (Down) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            Interlocked.Increment(ref Players);
            return new PlayerUpdateResponse();
        }

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            Task<PlayerUpdateResponse> answer = Down
                ? Task.FromException<PlayerUpdateResponse>(new RpcException(new Status(StatusCode.Unavailable, "down")))
                : Task.FromResult(RecordPlayer());
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                answer,
                Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }

        private PlayerUpdateResponse RecordPlayer() {
            Interlocked.Increment(ref Players);
            return new PlayerUpdateResponse();
        }

        public override ChannelsUpdateResponse UpdateChannels(ChannelsUpdateRequest request, CallOptions options) {
            if (Down) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            Interlocked.Increment(ref Lists);
            return new ChannelsUpdateResponse();
        }
    }

    private static void AddChannel(ChannelClientLookup lookup, int id, ChannelClient client) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object channel = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        Field<IDictionary>(lookup, "channels")[id] = channel;
    }

    private static void Set(object target, string name, object value) => target.GetType().GetField(name, Any)!.SetValue(target, value);

    [Test]
    public void AChannelGoesDownWhileAnotherIsDown_TheOthersAreStillTold() {
        var channels = new ChannelClientLookup();
        var up = new FakeChannel();
        AddChannel(channels, 1, new FakeChannel { Down = true });
        AddChannel(channels, 2, new FakeChannel { Down = true });
        AddChannel(channels, 3, up);
        var lookup = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        PlayerInfo player = Info(11, "player");
        player.Channel = 1;
        Set(lookup, "cache", new ConcurrentDictionary<long, PlayerInfo> { [11] = player });
        Set(lookup, "channels", channels);
        Set(lookup, "logger", new LoggerConfiguration().CreateLogger());
        channels.InjectDependencies(null!, lookup);
        object gone = Field<IDictionary>(channels, "channels")[1]!;

        MethodInfo inactive = typeof(ChannelClientLookup).GetMethod("Inactive", Any)!;
        Assert.DoesNotThrow(() => inactive.Invoke(channels, [gone]));
        Assert.That(up.Players, Is.EqualTo(1));
        Assert.That(up.Lists, Is.EqualTo(1));
    }
}
