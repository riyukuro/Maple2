using System;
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
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using Club = Maple2.Model.Game.Club.Club;
using ClubResponse = Maple2.Server.Channel.Service.ClubResponse;

namespace Maple2.Server.Tests.World;

// The guild, club and group chat messages go to the channels after the step released its lock: a channel that does not
// answer holds up no other request of the guild or club, no other club's rename and no other chat's invite. They still
// arrive in the order of the steps, and at the members of the step's moment.
public class ChannelCallOutsideLockTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int ChannelId = 1;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(3);

    private sealed class Players(Dictionary<long, PlayerInfo> infos) : IPlayerInfoProvider {
        public PlayerInfo? GetPlayerInfo(long id) => infos.GetValueOrDefault(id);
    }

    // Keeps each message as "case:receivers" and answers none while Answer is reset.
    private sealed class SlowChannel : ChannelClient {
        public readonly ConcurrentQueue<string> Messages = new();
        public readonly ManualResetEventSlim Called = new();
        public readonly ManualResetEventSlim Answer = new(true);

        private T Take<T>(object messageCase, IEnumerable<long> receivers, T response) {
            Messages.Enqueue($"{messageCase}:{string.Join(',', receivers.Order())}");
            Called.Set();
            Answer.Wait(TimeSpan.FromSeconds(20));
            return response;
        }

        public override ClubResponse Club(ClubRequest request, CallOptions options) =>
            Take(request.ClubCase, request.ReceiverIds, new ClubResponse());
        public override GuildResponse Guild(GuildRequest request, CallOptions options) =>
            Take(request.GuildCase, request.ReceiverIds, new GuildResponse());
        public override GroupChatResponse GroupChat(GroupChatRequest request, CallOptions options) =>
            Take(request.GroupChatCase, request.ReceiverIds, new GroupChatResponse());
    }

    private TestGameSession test = null!;
    private SlowChannel channel = null!;
    private ChannelClientLookup channels = null!;
    private PlayerInfoLookup playerLookup = null!;
    private Dictionary<long, PlayerInfo> infos = null!;
    private long[] ids = null!;

    private static PlayerInfo Info(long characterId, string name) {
        return new PlayerInfo(new CharacterInfo(characterId + 100, characterId, name, "", "", Gender.Male, Job.Newbie, 20), "",
            new AchievementInfo(), []) {
            Channel = ChannelId,
        };
    }

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        ids = [test.CharacterId, test.CharacterId + 500, test.CharacterId + 501, test.CharacterId + 502];
        infos = ids.Select((id, i) => (id, i)).ToDictionary(entry => entry.id, entry => Info(entry.id, $"Member{entry.i}"));
        channels = new ChannelClientLookup();
        channel = new SlowChannel();
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object entry = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), ChannelId, false, new IPEndPoint(IPAddress.Loopback, 0), channel, null, (ushort) 0, 0], null)!;
        ((System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!)[ChannelId] = entry;
        playerLookup = new PlayerInfoLookup(test.Storage, channels);
        var cache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(playerLookup)!;
        foreach ((long id, PlayerInfo info) in infos) {
            cache[id] = info;
        }
    }

    [TearDown]
    public void TearDown() {
        channel.Answer.Set();
        playerLookup.Dispose();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
    }

    private ClubManager StoreClub(ClubLookup lookup, string name, params long[] members) {
        Club club;
        using (GameStorage.Request db = test.Storage.Context()) {
            club = db.CreateClub(new Players(infos), name, members[0], members.Select(id => infos[id]).ToList())!;
        }
        using (var context = new Ms2Context(test.Options)) {
            context.Club.Find(club.Id)!.State = ClubState.Established;
            context.SaveChanges();
        }
        Assert.That(lookup.TryGet(club.Id, out ClubManager? manager), Is.True);
        return manager!;
    }

    private GuildManager StoreGuild() {
        var property = (GuildTable.Property) RuntimeHelpers.GetUninitializedObject(typeof(GuildTable.Property));
        property = property with { Level = 1, Capacity = 10 };
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property> { [1] = property }));
        Guild guild;
        using (GameStorage.Request db = test.Storage.Context()) {
            guild = db.CreateGuild("Guild", ids[0]) ?? throw new InvalidOperationException("guild row not created");
        }
        guild.Members[ids[0]] = new GuildMember { GuildId = guild.Id, Info = infos[ids[0]], Rank = 0 };
        return new GuildManager(guild) {
            GameStorage = test.Storage,
            ChannelClients = channels,
            TableMetadata = test.TableMetadata,
            ItemMetadata = test.ItemMetadata,
            ServerTableMetadata = test.ServerTableMetadata,
        };
    }

    // Runs the first step until the channel has its message and gives no answer, then the second beside it.
    private void SecondDoesNotWait<T>(Func<T> first, T firstResult, Func<T> second, T secondResult) {
        channel.Messages.Clear();
        channel.Called.Reset();
        channel.Answer.Reset();
        Task<T> held = Task.Factory.StartNew(first, TaskCreationOptions.LongRunning);
        try {
            Assert.That(channel.Called.Wait(Soon), Is.True, "the channel got the first message");
            Task<T> other = Task.Factory.StartNew(second, TaskCreationOptions.LongRunning);
            Assert.That(other.Wait(Soon), Is.True, "waited for the channel's answer to the first message");
            Assert.That(other.Result, Is.EqualTo(secondResult));
        } finally {
            channel.Answer.Set();
        }
        Assert.That(held.Wait(Soon), Is.True);
        Assert.That(held.Result, Is.EqualTo(firstResult));
    }

    [Test]
    public void Club_ASlowChannelHoldsUpNoOtherRequest() {
        using var lookup = new ClubLookup(channels, playerLookup, test.Storage, null!);
        ClubManager club = StoreClub(lookup, "Club", ids);

        SecondDoesNotWait(() => club.Leave(ids[3]), ClubError.none,
            () => club.ChangeLeader(ids[0], "Member1"), ClubError.none);

        // The leaver is told too; the leader change comes after it, to the three that are left.
        Assert.That(channel.Messages.First(), Is.EqualTo($"RemoveMember:{string.Join(',', ids)}"));
        Assert.That(channel.Messages.Last(), Does.EndWith($":{string.Join(',', ids.Take(3))}"));
        Assert.That(channel.Messages, Has.Count.GreaterThanOrEqualTo(2));
    }

    [Test]
    public void ClubRename_ASlowChannelHoldsUpNoOtherClubsRename() {
        using var lookup = new ClubLookup(channels, playerLookup, test.Storage, null!);
        ClubManager one = StoreClub(lookup, "One", ids[0], ids[1], ids[2]);
        ClubManager two = StoreClub(lookup, "Two", ids[1], ids[2], ids[3]);

        // The second club's own message waits for nobody's lock, but its channel is as slow: only its name is looked at.
        channel.Called.Reset();
        channel.Answer.Reset();
        Task<ClubError> held = Task.Factory.StartNew(() => one.Rename("OneNew"), TaskCreationOptions.LongRunning);
        Assert.That(channel.Called.Wait(Soon), Is.True);
        Task<ClubError> other = Task.Factory.StartNew(() => two.Rename("TwoNew"), TaskCreationOptions.LongRunning);
        Assert.That(SpinWait.SpinUntil(() => two.Club.Name == "TwoNew", Soon), Is.True, "waited for the other club's channel");
        channel.Answer.Set();
        Assert.That(Task.WaitAll([held, other], Soon), Is.True);
        Assert.That(new[] { held.Result, other.Result }, Is.All.EqualTo(ClubError.none));
    }

    [Test]
    public void Guild_ASlowChannelHoldsUpNoOtherRequest() {
        GuildManager guild = StoreGuild();
        Assert.That(guild.Join("Member0", infos[ids[1]]), Is.EqualTo(GuildError.none));

        SecondDoesNotWait(() => guild.Join("Member0", infos[ids[2]]), GuildError.none,
            () => guild.Join("Member0", infos[ids[3]]), GuildError.none);

        // Each join tells the members before it, not the one who joins.
        Assert.That(channel.Messages, Is.EqualTo(new[] {
            $"AddMember:{ids[0]},{ids[1]}",
            $"AddMember:{ids[0]},{ids[1]},{ids[2]}",
        }));
    }

    [Test]
    public void GroupChat_ASlowChannelHoldsUpNoOtherChatsInvite() {
        using var lookup = new GroupChatLookup(channels, playerLookup);
        Assert.That(lookup.Create(ids[0], out int oneId), Is.EqualTo(GroupChatError.none));
        Assert.That(lookup.Create(ids[1], out int twoId), Is.EqualTo(GroupChatError.none));
        Assert.That(lookup.TryGet(oneId, out GroupChatManager? one), Is.True);
        Assert.That(lookup.TryGet(twoId, out GroupChatManager? two), Is.True);
        channel.Called.Reset();
        channel.Answer.Reset();
        Task<GroupChatError> held = Task.Factory.StartNew(() => lookup.Invite(one!, ids[0], infos[ids[2]]), TaskCreationOptions.LongRunning);
        Assert.That(channel.Called.Wait(Soon), Is.True);
        Task<GroupChatError> other = Task.Factory.StartNew(() => lookup.Invite(two!, ids[1], infos[ids[3]]), TaskCreationOptions.LongRunning);
        Assert.That(SpinWait.SpinUntil(() => two!.GroupChat.Members.ContainsKey(ids[3]), Soon), Is.True, "waited for the other chat's channel");
        // A leave of the first chat beside its invite: its message comes after the invite's.
        Assert.That(Task.Run(() => one!.Leave(ids[2])).Wait(Soon), Is.True, "waited for the invite's answer");
        channel.Answer.Set();
        Assert.That(Task.WaitAll([held, other], Soon), Is.True);

        Assert.That(new[] { held.Result, other.Result }, Is.All.EqualTo(GroupChatError.none));
        Assert.That(channel.Messages.Where(message => !message.Contains(ids[1].ToString())), Is.EqualTo(new[] {
            $"AddMember:{ids[0]},{ids[2]}",
            $"RemoveMember:{ids[0]},{ids[2]}",
        }));
    }
}
