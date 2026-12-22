using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using Club = Maple2.Model.Game.Club.Club;
using ClubResponse = Maple2.Server.Channel.Service.ClubResponse;

namespace Maple2.Server.Tests.World;

// Two changes of one guild or club at once: the members hear of them in the order they were made, so what the last
// message says is what the World server keeps. The second change is made at the worst moment, as soon as the first
// one's step has released the lock.
public class ChannelMessageOrderTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int ChannelId = 1;
    private const int Room = 70001;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private sealed class Players(Dictionary<long, PlayerInfo> infos) : IPlayerInfoProvider {
        public PlayerInfo? GetPlayerInfo(long id) => infos.GetValueOrDefault(id);
    }

    private sealed class KeepingChannel : ChannelClient {
        public readonly ConcurrentQueue<GuildRequest> Guilds = new();
        public readonly ConcurrentQueue<ClubRequest> Clubs = new();

        public override ClubResponse Club(ClubRequest request, CallOptions options) {
            Clubs.Enqueue(request.Clone());
            return new ClubResponse();
        }

        public override GuildResponse Guild(GuildRequest request, CallOptions options) {
            Guilds.Enqueue(request.Clone());
            return new GuildResponse();
        }
    }

    // The next save puts Next at the head of what its step does once the lock is free.
    private sealed class AfterStep : SaveChangesInterceptor {
        public Action? Next;

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) {
            Action? next = Interlocked.Exchange(ref Next, null);
            if (next != null) {
                LockedSteps.Defer(next);
            }
            return result;
        }
    }

    private TestGameSession test = null!;
    private AfterStep afterStep = null!;
    private KeepingChannel channel = null!;
    private ChannelClientLookup channels = null!;
    private PlayerInfoLookup playerLookup = null!;
    private Dictionary<long, PlayerInfo> infos = null!;
    private long[] ids = null!;

    [SetUp]
    public void SetUp() {
        afterStep = new AfterStep();
        test = new TestGameSession(new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(afterStep)
            .Options);
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
        ids = [test.CharacterId, test.CharacterId + 500, test.CharacterId + 501];
        infos = ids.Select((id, i) => (id, i)).ToDictionary(entry => entry.id, entry =>
            new PlayerInfo(new CharacterInfo(entry.id + 100, entry.id, $"Member{entry.i}", "", "", Gender.Male, Job.Newbie, 20), "",
                new AchievementInfo(), []) {
                Channel = ChannelId,
            });
        channels = new ChannelClientLookup();
        channel = new KeepingChannel();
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
        playerLookup.Dispose();
        Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
    }

    private GuildManager StoreGuild() {
        var property = (GuildTable.Property) RuntimeHelpers.GetUninitializedObject(typeof(GuildTable.Property));
        property = property with { Level = 1, Capacity = 10, FundMax = 100_000, DonateMax = 3, CheckInFund = 30, CheckInExp = 5, RaidExp = 18, RaidFund = 40 };
        IReadOnlyDictionary<int, GuildTable.House> houses = new Dictionary<int, GuildTable.House> {
            [1] = new(66100001, 1, 50, 10, []),
            [2] = new(66100011, 1, 50, 10, []),
        };
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>> {
                [1] = new Dictionary<short, GuildTable.Buff> { [1] = new(1, 1, 1, 20, 0, 10080), [2] = new(1, 2, 1, 30, 30, 10080) },
            },
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>> { [1] = houses, [2] = houses },
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>> {
                [GuildNpcType.Goods] = new Dictionary<short, GuildTable.Npc> { [1] = new(GuildNpcType.Goods, 1, 1, 1, 25) },
            },
            new Dictionary<short, GuildTable.Property> { [1] = property },
            Raids: new Dictionary<int, GuildTable.Raid> { [Room] = new(Room, 300, 1f, 1f) }));
        Guild guild;
        using (GameStorage.Request db = test.Storage.Context()) {
            guild = db.CreateGuild("Guild", ids[0]) ?? throw new InvalidOperationException("guild row not created");
        }
        foreach (long id in ids) {
            guild.Members[id] = new GuildMember { GuildId = guild.Id, Info = infos[id], Rank = 0, JoinTime = 1000 };
        }
        guild.Funds = 1000;
        return new GuildManager(guild) {
            GameStorage = test.Storage,
            ChannelClients = channels,
            TableMetadata = test.TableMetadata,
            ItemMetadata = test.ItemMetadata,
            ServerTableMetadata = test.ServerTableMetadata,
        };
    }

    // Makes the first change, and the second on another thread as soon as the first one's step is over.
    private void Both<T>(Func<T> first, Func<T> second, T none) {
        T? other = default;
        bool made = false;
        afterStep.Next = () => {
            Task<T> task = Task.Factory.StartNew(second, TaskCreationOptions.LongRunning);
            made = task.Wait(Soon);
            other = made ? task.Result : default;
        };
        Assert.That(first(), Is.EqualTo(none));
        Assert.That(made, Is.True, "the second change was made");
        Assert.That(other, Is.EqualTo(none));
    }

    public sealed record Change(string Name, Func<GuildManager, long, int, GuildError> Make, Func<GuildRequest, object?> Told, Func<Guild, object?> Kept) {
        public override string ToString() => Name;
    }

    private static readonly Change[] Values = [
        new("notice", (guild, id, n) => guild.UpdateNotice(id, $"Notice{n}"), request => request.UpdateNotice?.Message, guild => guild.Notice),
        new("emblem", (guild, id, n) => guild.UpdateEmblem(id, $"Emblem{n}"), request => request.UpdateEmblem?.Emblem, guild => guild.Emblem),
        new("rank", (guild, id, n) => guild.UpdateRank(id, 2, $"Rank{n}", GuildPermission.InviteMembers), request => request.UpdateRank?.Name,
            guild => guild.Ranks.Single(rank => rank.Id == 2).Name),
        new("focus", (guild, id, n) => guild.UpdateFocus(id, true, n), request => request.UpdateFocus?.Focus, guild => (int) guild.Focus),
        new("poster", (guild, id, n) => guild.AddOrUpdatePoster(1, $"Picture{n}", id, "Member0", n), request => request.UpdatePoster?.Picture,
            guild => guild.Posters.Single().Picture),
        new("name", (guild, id, n) => guild.Rename(id, $"Name{n}"), request => request.Rename?.Name, guild => guild.Name),
        new("championship record", (guild, id, n) => {
            guild.EndPvp(new GuildPvpMatch(), won: n == 1, fought: false, point: 10, [id], [id], DateTime.Now);
            return GuildError.none;
        }, request => request.PvpRating?.Pvp, guild => JsonSerializer.Serialize(guild.Pvp)),
    ];

    [TestCaseSource(nameof(Values))]
    public void Guild_TheLastMessageHoldsTheValueKept(Change change) {
        GuildManager manager = StoreGuild();

        Both(() => change.Make(manager, ids[0], 1), () => change.Make(manager, ids[0], 2), GuildError.none);

        object?[] told = channel.Guilds.Select(change.Told).Where(value => value != null).ToArray();
        Assert.That(told, Has.Length.EqualTo(2));
        Assert.That(told[0], Is.Not.EqualTo(told[1]));
        Assert.That(told[1], Is.EqualTo(change.Kept(manager.Guild)));
    }

    private static readonly TestCaseData[] FundChanges = [
        Fund("check-in", (guild, id) => guild.CheckIn(id)),
        Fund("skill upgrade", (guild, id) => guild.UpgradeBuff(id, 1)),
        Fund("skill use", (guild, id) => guild.UseBuff(id, 1)),
        Fund("quest reward", (guild, id) => guild.AddExpFund(id, 7, 7)),
        Fund("shop buy", (guild, id) => guild.SpendFund(id, 100)),
        Fund("house upgrade", (guild, id) => guild.UpgradeHouse(id, 1)),
        Fund("house theme", (guild, id) => guild.ChangeHouseTheme(id, 2)),
        Fund("npc upgrade", (guild, id) => guild.UpgradeNpc(id, GuildNpcType.Goods)),
        Fund("donation", (guild, id) => guild.Donate(id, 1, 200, out _)),
        Fund("raid clear", (guild, id) => guild.RaidClear(id, Room)),
    ];

    private static TestCaseData Fund(string name, Func<GuildManager, long, GuildError> make) => new TestCaseData(make).SetArgDisplayNames(name);

    [TestCaseSource(nameof(FundChanges))]
    public void Guild_TheLastMessageHoldsTheFundKept(Func<GuildManager, long, GuildError> make) {
        GuildManager manager = StoreGuild();

        Both(() => make(manager, ids[0]), () => manager.AddExpFund(ids[1], 3, 3), GuildError.none);

        GuildRequest.Types.UpdateContribution[] told = channel.Guilds.Where(request => request.UpdateContribution != null)
            .Select(request => request.UpdateContribution).ToArray();
        Assert.That(told, Has.Length.EqualTo(2));
        Assert.That((told[1].GuildExp, told[1].GuildFund), Is.EqualTo((manager.Guild.Experience, manager.Guild.Funds)));
    }

    private ClubManager StoreClub(ClubLookup lookup) {
        Club club;
        using (GameStorage.Request db = test.Storage.Context()) {
            club = db.CreateClub(new Players(infos), "Club", ids[0], ids.Select(id => infos[id]).ToList())!;
        }
        using (var context = new Ms2Context(test.Options)) {
            context.Club.Find(club.Id)!.State = ClubState.Established;
            context.SaveChanges();
        }
        Assert.That(lookup.TryGet(club.Id, out ClubManager? manager), Is.True);
        return manager!;
    }

    [Test]
    public void Club_TheLastMessageHoldsTheBuffKept() {
        using var lookup = new ClubLookup(channels, playerLookup, test.Storage, null!);
        ClubManager club = StoreClub(lookup);

        Both(() => club.SetBuff(ids[0], 1, 1), () => club.SetBuff(ids[0], 2, 1), ClubError.none);

        Assert.That(channel.Clubs.Select(request => request.UpdateBuff?.BuffId), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(club.Club.BuffId, Is.EqualTo(2));
    }

    [Test]
    public void Club_ARenameIsToldBeforeTheChangeAfterIt() {
        using var lookup = new ClubLookup(channels, playerLookup, test.Storage, null!);
        ClubManager club = StoreClub(lookup);

        Both(() => club.Rename("Renamed"), () => club.Leave(ids[2]), ClubError.none);

        Assert.That(channel.Clubs.Select(request => request.ClubCase), Is.EqualTo(new[] {
            ClubRequest.ClubOneofCase.Rename, ClubRequest.ClubOneofCase.RemoveMember,
        }));
    }
}
