using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Microsoft.Extensions.Caching.Memory;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// WorldService.Disconnect (a login of the account, a character select, a GM) of a player on the way to another
// channel: the session on the target channel can be loaded and play while the record still names the channel it
// left (its login writes the new channel after the load). Before, only the record's channel was asked, which has
// no session any more, so the session on the target channel played on next to the login that ended the account.
public class DisconnectChannelChangeTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long CharacterId = 11;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<long> Disconnects = [];
        public bool HasSession;
        public bool Held;
        // The session's close took longer than the channel waits for it.
        public bool StillCloses;
        public bool Unreachable;
        // How many asks find nobody before the channel lists its session.
        public int ListsAfter;
        public readonly System.Threading.ManualResetEventSlim Asked = new();
        // A channel whose answer waits (its session's close) until the other channel was asked, or the wait ran out.
        public FakeChannel? WaitsFor;
        public bool SawTheOtherAsked;
        // A session whose close lasts until the test sets this.
        public System.Threading.ManualResetEventSlim? Closes;
        // The client was closed with its channel: it throws, and no RpcException.
        public bool ClientClosed;

        public override DisconnectResponse Disconnect(DisconnectRequest request, CallOptions options) {
            lock (Disconnects) {
                Disconnects.Add(request.CharacterId);
            }
            Asked.Set();
            if (WaitsFor != null) {
                SawTheOtherAsked = WaitsFor.Asked.Wait(2000);
            }
            if (Unreachable) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            if (ClientClosed) {
                throw new ObjectDisposedException("client");
            }
            if (HasSession) {
                Closes?.Wait(20000);
            }
            if (ListsAfter > 0) {
                ListsAfter--;
                return new DisconnectResponse();
            }
            bool had = HasSession;
            HasSession = false; // ended
            return new DisconnectResponse { Success = had, Held = had && Held, Ended = had && !StillCloses };
        }

        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) => new();

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                System.Threading.Tasks.Task.FromResult(new PlayerUpdateResponse()),
                System.Threading.Tasks.Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }
    }

    private FakeChannel left = null!;
    private FakeChannel target = null!;
    private FakeChannel third = null!;
    private ConcurrentDictionary<long, PlayerInfo> players = null!;
    private WorldServer worldServer = null!;
    private WorldService service = null!;

    private static void AddChannel(ChannelClientLookup lookup, int id, ChannelClient client) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object channel = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        var channels = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        channels[id] = channel;
    }

    private static void Set(object target, string name, object value) {
        for (Type? type = target.GetType(); type != null; type = type.BaseType) {
            FieldInfo? field = type.GetField(name, Any | BindingFlags.DeclaredOnly);
            if (field != null) {
                field.SetValue(target, value);
                return;
            }
        }
        throw new MissingFieldException(target.GetType().Name, name);
    }

    private TimeSpan listedWait;
    private TimeSpan entryWait;

    [TearDown]
    public void TearDown() {
        WorldService.ArrivalListedWait = listedWait;
        WorldService.EarlierEntryWait = entryWait;
    }

    [SetUp]
    public void SetUp() {
        listedWait = WorldService.ArrivalListedWait;
        entryWait = WorldService.EarlierEntryWait;
        var channels = new ChannelClientLookup();
        left = new FakeChannel();
        target = new FakeChannel();
        third = new FakeChannel();
        AddChannel(channels, 1, left);
        AddChannel(channels, 2, target);
        AddChannel(channels, 3, third);

        // The lookup's cache only: no database and no sync loop.
        var lookup = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        players = new ConcurrentDictionary<long, PlayerInfo>();
        Set(lookup, "cache", players);
        Set(lookup, "channels", channels);
        Set(lookup, "logger", new LoggerConfiguration().CreateLogger());
        players[CharacterId] = new PlayerInfo(new CharacterInfo(CharacterId, CharacterId, "player", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) {
            Channel = 1,
        };

        worldServer = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        GC.SuppressFinalize(worldServer);
        Set(worldServer, "<Migrations>k__BackingField", new Maple2.Server.Core.Helpers.MigrationTracker(WorldServer.MigrationLifetime));
        Set(worldServer, "playerInfoLookup", lookup);

        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        Set(service, "channelClients", channels);
        Set(service, "playerLookup", lookup);
        Set(service, "worldServer", worldServer);
        Set(service, "fieldWarLookup", new FieldWarLookup(channels, null!));
        Set(service, "tokenCache", new MemoryCache(new MemoryCacheOptions()));
        Set(service, "logger", new LoggerConfiguration().CreateLogger());
    }

    private DisconnectResponse Disconnect() {
        return service.Disconnect(new DisconnectRequest { CharacterId = CharacterId, Force = true }, null!).Result;
    }

    [Test]
    public void ASessionThatArrivedOnTheTarget_IsEnded() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        target.HasSession = true;

        Assert.Multiple(() => {
            Assert.That(Disconnect().Success, Is.True);
            Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // The client was closed on the way: no session anywhere, and the token lives for up to 120 s more. The login that
    // asks for the end goes on at once and does not wait for the token (LoginEndsTokensTests: it ends it).
    [TestCase(1)]
    [TestCase(60)]
    [TestCase(110)]
    public void AClientClosedDuringItsMove_LogsInAtOnce(int secondsAgo) {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow.AddSeconds(-secondsAgo));

        DisconnectResponse answer = Disconnect();
        Assert.Multiple(() => {
            Assert.That(answer.Success, Is.True);
            Assert.That(answer.Held, Is.True);
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // The session that left is still closing on the record's channel (after its move's save) while the client
    // already loads or plays on the target: both are ended. Before, the target was asked only when the record's
    // channel found no session, and the one on the target played on next to the login.
    [Test]
    public void ASessionStillClosingOnTheRecordsChannel_AlsoEndsTheOneOnTheTarget() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        left.HasSession = true;
        target.HasSession = true;

        Assert.Multiple(() => {
            Assert.That(Disconnect().Success, Is.True);
            Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // Both channels are asked at once: each answers only after its session's close, and the login waits for the
    // longer of the two, not their sum. Before, the target was asked after the record's channel had answered.
    [Test]
    public void BothChannels_AreAskedAtOnce() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        left.HasSession = true;
        target.HasSession = true;
        left.WaitsFor = target;
        target.WaitsFor = left;

        Assert.That(Disconnect().Success, Is.True);
        Assert.Multiple(() => {
            Assert.That(left.SawTheOtherAsked, Is.True);
            Assert.That(target.SawTheOtherAsked, Is.True);
        });
    }

    // The answer says whether every session that was found has closed: a login that ran beside it goes on only then.
    [TestCase(false, false, true)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    public void TwoSessions_AreEndedWhenBothHaveClosed(bool leftStillCloses, bool targetStillCloses, bool ended) {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        left.HasSession = true;
        left.StillCloses = leftStillCloses;
        target.HasSession = true;
        target.StillCloses = targetStillCloses;

        DisconnectResponse response = Disconnect();

        Assert.That((response.Success, response.Ended), Is.EqualTo((true, ended)));
    }

    // The client has not reached the target yet: the target finds no session, and the kick still succeeds by the
    // record's channel.
    [Test]
    public void ASessionOnTheRecordsChannelOnly_Succeeds() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        left.HasSession = true;

        Assert.Multiple(() => {
            Assert.That(Disconnect().Success, Is.True);
            Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
        });
    }

    [Test]
    public void NoChannelChange_AsksTheRecordsChannelOnly() {
        left.HasSession = true;

        Disconnect();

        Assert.Multiple(() => {
            Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.Disconnects, Is.Empty);
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // The connection was lost on the way: the session that left is closed, and the client never used its token. Nobody
    // is playing, so the login that asks goes on. Before, it was told once that the account is in game.
    [TestCase(true)]
    [TestCase(false)]
    public void NoChannelHasASession_NobodyWasPlaying(bool moving) {
        if (moving) {
            worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        }

        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That((response.Success, response.Held), Is.EqualTo((true, true)));
            Assert.That(new[] { left, target, third }, Has.All.Matches<FakeChannel>(channel => channel.Disconnects.Count == 1));
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // The token was used, but no channel lists the session yet: somebody is about to play.
    [Test]
    public void AnArrivalNoChannelListsYet_IsNotNobody() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        worldServer.Migrations.Arrive(CharacterId, 2, DateTime.UtcNow);

        DisconnectResponse response = Disconnect();

        Assert.That((response.Success, response.Held, response.Ended), Is.EqualTo((true, false, false)));
    }

    // The note of the move is over (a load longer than its lifetime), and the session is on that channel: it is ended.
    // Before, only the record's channel was asked, and it played on next to the login.
    [TestCase(false)]
    [TestCase(true)]
    public void ASessionOnAChannelNobodyNamed_IsEnded(bool held) {
        third.HasSession = true;
        third.Held = held;

        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That(third.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That((response.Success, response.Held, response.Ended), Is.EqualTo((true, held, true)));
        });
    }

    [Test]
    public void AChannelThatDoesNotAnswer_IsNotNobody() {
        third.Unreachable = true;

        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That((response.Success, response.Held, response.Ended), Is.EqualTo((true, false, false)));
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // A ban names the account: its online character is ended, whichever it is. Before, only the named character was
    // looked for, and a player on another character of the banned account played on.
    [TestCase(CharacterId)]
    [TestCase(12)]
    public void ByAccount_EndsTheCharacterThatIsOnline(long named) {
        players[12] = new PlayerInfo(new CharacterInfo(CharacterId, 12, "second", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) { Channel = -1 };
        left.HasSession = true;

        DisconnectResponse response = service.Disconnect(new DisconnectRequest {
            CharacterId = named, AccountId = CharacterId, Force = true,
        }, null!).Result;

        Assert.That(response.Success, Is.True);
        Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
    }

    // The account id of a player who is not online ends nobody else.
    [Test]
    public void ByAccount_NobodyOnline_EndsNobody() {
        players[12] = new PlayerInfo(new CharacterInfo(99, 12, "second", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) { Channel = -1 };
        left.HasSession = true;

        var error = Assert.Throws<RpcException>(() => service.Disconnect(new DisconnectRequest { CharacterId = 12, AccountId = 99, Force = true }, null!));

        Assert.That(error!.StatusCode, Is.EqualTo(StatusCode.NotFound));
        Assert.That(left.Disconnects, Is.Empty);
    }

    private const long Second = 12;
    private static readonly string Machine = Guid.NewGuid().ToString();

    private void AddSecond(int channel = -1) {
        players[Second] = new PlayerInfo(new CharacterInfo(CharacterId, Second, "second", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) { Channel = (short) channel };
    }

    // The session was let in on channel 2 and still loads: its record says offline until the load is over.
    private void StillLoading() {
        players[CharacterId].Channel = -1;
        worldServer.Migrations.Arrive(CharacterId, 2, DateTime.UtcNow, accountId: CharacterId);
    }

    private PlayerInfoResponse AccountInfo() => service.AccountInfo(new PlayerInfoRequest { AccountId = CharacterId }, null!).Result;

    // A login and a character select ask for the account's session and end it. Before, one that still loaded was not
    // named to them, and it played on next to the new one.
    [Test]
    public void ASessionThatStillLoads_IsInTheGame_AndIsEnded() {
        StillLoading();
        target.HasSession = true;

        PlayerInfoResponse online = AccountInfo();
        Assert.That((online.CharacterId, online.Channel), Is.EqualTo((CharacterId, 2)));
        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That((response.Success, response.Held, response.Ended), Is.EqualTo((true, false, true)));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(left.Disconnects, Is.Empty);
            Assert.That(AccountInfo().CharacterId, Is.Zero, "still named after its end");
        });
    }

    // The World let it in a moment ago and the channel has not listed it: it is asked again.
    [Test]
    public void ASessionThatIsNotListedYet_IsAskedForAgain() {
        StillLoading();
        target.HasSession = true;
        target.ListsAfter = 3;

        DisconnectResponse response = Disconnect();

        Assert.That((response.Success, response.Held, target.Disconnects.Count), Is.EqualTo((true, false, 4)));
    }

    // The client was gone before its channel made the session: nobody plays, and the login goes on.
    [Test]
    public void AnEntryThatNeverCame_IsNobody() {
        WorldService.ArrivalListedWait = TimeSpan.FromMilliseconds(120);
        StillLoading();

        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That((response.Success, response.Held), Is.EqualTo((true, true)));
            Assert.That(AccountInfo().CharacterId, Is.Zero);
        });
    }

    // No answer: the session can be there, so the login is told that the account is in the game.
    [Test]
    public void AnEntryOnAChannelThatDoesNotAnswer_IsNotNobody() {
        StillLoading();
        target.Unreachable = true;

        DisconnectResponse response = Disconnect();

        Assert.That((response.Success, response.Held, response.Ended), Is.EqualTo((true, false, false)));
        Assert.That(AccountInfo().Channel, Is.EqualTo(2));
    }

    private ulong Token(bool select) => service.MigrateOut(new MigrateOutRequest {
        AccountId = CharacterId, CharacterId = Second, MachineId = Machine, Server = Maple2.Server.World.Service.Server.Game, Channel = 3, EndsEarlier = select,
    }, null!).Result.Token;

    private MigrateInResponse Enter(ulong token) =>
        service.MigrateIn(new MigrateInRequest { AccountId = CharacterId, Token = token, MachineId = Machine }, null!).Result;

    // Two clients of one account, both past the login: the first entered after the second's token was made. The
    // second's entry ends the first's session, loading or in the game, before it is answered.
    [TestCase(true)]
    [TestCase(false)]
    public void AnEntryOfASelect_EndsTheAccountsSessionFirst(bool loading) {
        AddSecond();
        players[CharacterId].Channel = -1;
        ulong token = Token(select: true);
        if (loading) {
            StillLoading();
        } else {
            players[CharacterId].Channel = 2;
        }
        target.HasSession = true;

        MigrateInResponse entered = Enter(token);

        Assert.Multiple(() => {
            Assert.That(entered.CharacterId, Is.EqualTo(Second));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.HasSession, Is.False);
            Assert.That((AccountInfo().CharacterId, AccountInfo().Channel), Is.EqualTo((Second, 3)), "the new entry is the account's session now");
        });
    }

    // A move between channels is the same session going on: it ends nobody.
    [Test]
    public void AnEntryOfAMove_EndsNobody() {
        AddSecond(channel: 2);
        players[CharacterId].Channel = -1;
        target.HasSession = true;

        Enter(Token(select: false));

        Assert.That(target.Disconnects, Is.Empty);
    }

    // The earlier session's end takes too long: the entry is answered all the same, before its caller gives up.
    [Test]
    public void AnEntryOfASelect_WaitsOnlySoLong() {
        WorldService.EarlierEntryWait = TimeSpan.FromMilliseconds(100);
        AddSecond();
        players[CharacterId].Channel = -1;
        ulong token = Token(select: true);
        StillLoading();
        target.HasSession = true;
        target.WaitsFor = left; // its answer takes 2 s

        long start = Environment.TickCount64;
        Enter(token);

        Assert.That(Environment.TickCount64 - start, Is.LessThan(1500));
        Assert.That(target.Asked.Wait(5000), Is.True);
    }

    private const long Another = 13;

    // The token of a character select (or a move) of one of the account's characters to a channel.
    private ulong TokenOf(long character, int channel) => service.MigrateOut(new MigrateOutRequest {
        AccountId = CharacterId, CharacterId = character, MachineId = Machine, Server = Maple2.Server.World.Service.Server.Game, Channel = channel, EndsEarlier = true,
    }, null!).Result.Token;

    // The first session of the account is on channel 2 and its close lasts until `closes` is set. A second entry, on
    // channel 3, waits for that close.
    private Task<MigrateInResponse> SecondWaits(long character, bool firstLoads, System.Threading.ManualResetEventSlim closes) {
        WorldService.ArrivalListedWait = TimeSpan.FromMilliseconds(100);
        AddSecond();
        players[Another] = new PlayerInfo(new CharacterInfo(CharacterId, Another, "another", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) { Channel = -1 };
        players[CharacterId].Channel = -1;
        ulong token = TokenOf(character, 3);
        if (firstLoads) {
            StillLoading();
        } else {
            players[CharacterId].Channel = 2;
        }
        target.HasSession = true;
        target.Closes = closes;

        Task<MigrateInResponse> second = Task.Run(() => Enter(token));
        Assert.That(target.Asked.Wait(20000), Is.True);
        // The channel can be asked before the entry is noted, and a disconnect by character finds nobody until then.
        Assert.That(System.Threading.SpinWait.SpinUntil(() => worldServer.Migrations.ArrivalOf(character, DateTime.UtcNow)?.Channel == 3, 20000), Is.True);
        Assert.That(second.IsCompleted, Is.False);
        return second;
    }

    private static StatusCode? Refused(Task<MigrateInResponse> entry) {
        try {
            entry.Wait(20000);
            return null;
        } catch (AggregateException ex) {
            return (ex.Flatten().InnerException as RpcException)?.StatusCode;
        }
    }

    // Three clients of one account. The third finds the second waiting for the first's close: the second is not in the
    // game, so no channel can end it. Before, it was let in after its wait and played next to the third.
    [Test]
    public void AnEntryThatWaits_IsRefused_WhenALaterOneCame([Values(CharacterId, Second)] long character, [Values] bool firstLoads) {
        using var closes = new System.Threading.ManualResetEventSlim();
        Task<MigrateInResponse> second = SecondWaits(character, firstLoads, closes);

        ulong token = TokenOf(Another, 1);
        Task<MigrateInResponse> later = Task.Run(() => Enter(token));
        Assert.That(third.Asked.Wait(20000), Is.True, "the later entry asks for the second");
        closes.Set();

        Assert.Multiple(() => {
            Assert.That(Refused(second), Is.EqualTo(StatusCode.FailedPrecondition));
            Assert.That(later.Result.CharacterId, Is.EqualTo(Another));
            Assert.That((AccountInfo().CharacterId, AccountInfo().Channel), Is.EqualTo((Another, 1)), "the later entry is the account's session");
        });
    }

    // The same with a third client that is at the login only, or a ban: the account has no session after it.
    [TestCase(true)]
    [TestCase(false)]
    public void AnEntryThatWaits_IsRefused_WhenTheAccountsSessionIsEnded(bool login) {
        using var closes = new System.Threading.ManualResetEventSlim();
        Task<MigrateInResponse> second = SecondWaits(Second, true, closes);

        if (login) {
            service.EndTokens(new EndTokensRequest { AccountId = CharacterId }, null!);
        } else {
            service.Disconnect(new DisconnectRequest { CharacterId = Second, Force = true }, null!);
        }
        closes.Set();

        Assert.That(Refused(second), Is.EqualTo(StatusCode.FailedPrecondition));
        Assert.That(AccountInfo().CharacterId, Is.Zero, "the refused entry is still named");
    }

    // The entry after the refused one is as any other: nobody is locked out.
    [Test]
    public void AfterARefusedEntry_TheNextOneIsLetIn() {
        using var closes = new System.Threading.ManualResetEventSlim();
        Task<MigrateInResponse> second = SecondWaits(Second, true, closes);
        service.EndTokens(new EndTokensRequest { AccountId = CharacterId }, null!);
        closes.Set();
        Assert.That(Refused(second), Is.EqualTo(StatusCode.FailedPrecondition));

        Assert.That(Enter(TokenOf(Second, 3)).CharacterId, Is.EqualTo(Second));
        Assert.That((AccountInfo().CharacterId, AccountInfo().Channel), Is.EqualTo((Second, 3)));
    }

    // The third entry waits for the first session's save too, not only for the second entry: loaded before that save,
    // it would play with the items the first session had used up, and the save would be thrown away.
    [Test]
    public void ALaterEntry_WaitsForEveryEarlierSession([Values(CharacterId, Second)] long character, [Values] bool firstLoads) {
        using var closes = new System.Threading.ManualResetEventSlim();
        Task<MigrateInResponse> second = SecondWaits(character, firstLoads, closes);

        ulong token = TokenOf(Another, 1);
        Task<MigrateInResponse> later = Task.Run(() => Enter(token));
        bool early = later.Wait(1500);
        closes.Set();

        Assert.That(early, Is.False, "let in before the first session's save");
        Assert.That(later.Result.CharacterId, Is.EqualTo(Another));
        Refused(second);
    }

    // The channel of the earlier session is gone: the entry goes on.
    [TestCase(true)]
    [TestCase(false)]
    public void AnEntryOfASelect_GoesOn_WhenTheEarlierChannelIsGone(bool loading) {
        AddSecond();
        players[CharacterId].Channel = -1;
        ulong token = Token(select: true);
        if (loading) {
            StillLoading();
        } else {
            players[CharacterId].Channel = 2;
        }
        target.ClientClosed = true;

        Assert.That(Enter(token).CharacterId, Is.EqualTo(Second));
    }

    // A session can load for longer than its channel needs to list it: it waits for the close of an earlier one there.
    // It is ended all the same. A channel that does not answer keeps the account out only as long as before.
    [TestCase(false, false)]
    [TestCase(true, true)]
    public void ASessionThatLoadsForLong_IsStillEnded(bool unreachable, bool held) {
        Set(worldServer, "<Migrations>k__BackingField", new Maple2.Server.Core.Helpers.MigrationTracker(WorldServer.MigrationLifetime, WorldServer.ArrivalLifetime, WorldServer.LoadLifetime));
        players[CharacterId].Channel = -1;
        worldServer.Migrations.Arrive(CharacterId, 2, DateTime.UtcNow - WorldServer.ArrivalLifetime - TimeSpan.FromSeconds(1), accountId: CharacterId);
        target.HasSession = true;
        target.Unreachable = unreachable;

        Assert.That(AccountInfo().Channel, Is.EqualTo(2));
        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That((response.Success, response.Held), Is.EqualTo((true, held)));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(AccountInfo().CharacterId, Is.Zero);
        });
    }

    // Longer than a channel waits for the close of an earlier session before it loads the next one.
    [Test]
    public void TheLoadLifetime_IsLongerThanTheLongestClose() {
        Assert.That(WorldServer.LoadLifetime, Is.GreaterThan(Maple2.Server.Game.Service.ChannelService.CloseWait));
    }
}
