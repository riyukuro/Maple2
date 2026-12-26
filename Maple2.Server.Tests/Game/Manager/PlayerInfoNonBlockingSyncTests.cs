using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Packets.Helper;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using ModelItem = Maple2.Model.Game.Item;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Tests.Game.Manager;

// Proves that gameplay PlayerInfo updates (equip, gear score, dungeon limits, level, job, VIP) never block
// the field thread on World gRPC or World's channel fan-out, wake World's sync loop immediately without waiting
// for the 2 s timer, keep FIFO order, and safely lock PlayerInfo during concurrent SetFields / Update reads.
public class PlayerInfoNonBlockingSyncTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int GearRoomId = 23048099;

    private sealed class BlockedChannelClient(ManualResetEventSlim gate) : ChannelClient {
        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) {
            gate.Wait();
            return new PlayerUpdateResponse();
        }

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            Task<PlayerUpdateResponse> answer = Task.Run(() => {
                gate.Wait();
                return new PlayerUpdateResponse();
            });
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                answer,
                Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }
    }

    private sealed class ForwardingChannelClient(ChannelService service, ManualResetEventSlim received) : ChannelClient {
        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) {
            PlayerUpdateResponse res = service.UpdatePlayer(request, null!).GetAwaiter().GetResult();
            received.Set();
            return res;
        }

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            PlayerUpdateResponse res = service.UpdatePlayer(request, null!).GetAwaiter().GetResult();
            received.Set();
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                Task.FromResult(res),
                Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }
    }

    private static void AddActiveChannel(ChannelClientLookup channels, int id, ChannelClient client) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object status = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
        object entry = Activator.CreateInstance(channelType, Any, null,
            [status, id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!;
        entries[id] = entry;
    }

    private static UserStatTable TestUserStats() {
        var levels = new Dictionary<short, IReadOnlyDictionary<BasicAttribute, long>>();
        for (short lv = 1; lv <= 70; lv++) {
            levels[lv] = new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 1000 + lv * 10 };
        }
        return new UserStatTable(new Dictionary<JobCode, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>>> {
            [JobCode.Newbie] = levels,
            [JobCode.RuneBlader] = levels,
        });
    }

    private static ItemMetadata BladeMetadata(int id, int gearScore) {
        ItemMetadata meta = TestGameSession.Metadata(id, EquipSlot.RH, type: 1, slotMax: 1);
        return meta with {
            Property = meta.Property with { GearScore = gearScore, Rank = 5, Type = 1 },
            Limit = meta.Limit with { Level = 1 },
        };
    }

    // Equipping gear triggers SendGearScore + UpdateDungeonEnterLimit; neither may block the field thread when World hangs.
    [Test]
    public void EquipAndLimits_DoNotBlockFieldThreadWhenWorldIsBlocked() {
        var test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(GearRoomId, 90000310);
        room = room with { Limit = room.Limit with { MinLevel = 1, GearScore = 500, MinUserCount = 1, MaxUserCount = 4 } };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [GearRoomId] = room }));
        test.SetTable(new SetItemTable(new Dictionary<int, SetItemTable.Entry>()));
        var none = new JobTable.Tutorial(0, 0, 0, [], [], [], []);
        var emptySkills = new Dictionary<SkillRank, JobTable.Skill[]> {
            [SkillRank.Basic] = [],
            [SkillRank.Awakening] = [],
        };
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(none, emptySkills, []),
            [JobCode.RuneBlader] = new(none, emptySkills, []),
        }));
        ModelItem weapon = test.Store(BladeMetadata(15400099, 2000));
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        GameSession session = test.Session;
        session.Player.Value.Character.Level = 50;
        session.Player.Value.Character.Job = Job.RuneBlader;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(session.Player, session.Field);
        session.Ride = new RideManager(session);
        typeof(ConfigManager).GetField("session", Any)!.SetValue(session.Config, session);
        typeof(ConfigManager).GetField("statAttributes", Any)!.SetValue(session.Config, new StatAttributes(new Dictionary<string, int>()));
        typeof(ConfigManager).GetField("skillPoints", Any)!.SetValue(session.Config, new SkillPoint());
        typeof(ConfigManager).GetField("hotBars", Any)!.SetValue(session.Config, new List<HotBar>());
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill))!.SetValue(session.Config, new SkillManager(session, new SkillBook()));
        session.Stats = new StatsManager(session.Player, TestUserStats());

        using var storage = new PlayerInfoStorage(test.World);
        typeof(GameSession).GetProperty("PlayerInfo")!.SetValue(session, storage);
        session.Dungeon.UpdateDungeonEnterLimit();
        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);

        using var hang = new ManualResetEventSlim(false);
        test.World.PlayerUpdateHang = hang;
        test.World.PlayerUpdates.Clear();
        test.World.PlayerUpdateDeadlines.Clear();

        var equipHandler = new ItemEquipHandler();
        try {
            var sw = Stopwatch.StartNew();
            Task equipTask = Task.Run(() => equipHandler.Handle(session, TestGameSession.Packet(w => {
                w.WriteByte(0);
                w.WriteLong(weapon.Uid);
                w.WriteSlot(EquipSlot.RH);
                w.WriteByte(0);
            })));
            bool finishedWithoutWorld = equipTask.Wait(TimeSpan.FromMilliseconds(200));
            sw.Stop();

            Assert.That(finishedWithoutWorld, Is.True, "Equip must not block the field thread while World UpdatePlayer is stalled");
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(200));
        } finally {
            hang.Set();
        }

        // Once World unblocks, queued updates flush in strict FIFO order with bounded gRPC deadlines.
        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);
        int gsIndex = test.World.PlayerUpdates.FindIndex(u => u.HasGearScore && u.GearScore >= 500);
        int limitIndex = test.World.PlayerUpdates.FindIndex(u => u.DungeonEnterLimits.Count > 0);
        Assert.That(gsIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(limitIndex, Is.GreaterThan(gsIndex));
        Assert.That(test.World.PlayerUpdateDeadlines, Is.All.Not.Null);

        // An Unavailable RpcException on one update must not kill the background dispatcher for subsequent updates.
        test.World.PlayerUpdateHang = null;
        test.World.PlayerUpdateError = new RpcException(new Status(StatusCode.Unavailable, "world down"));
        storage.SendUpdateAsync(new PlayerUpdateRequest { AccountId = test.AccountId, CharacterId = test.CharacterId, GearScore = 111, Async = false });
        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);

        test.World.PlayerUpdateError = null;
        storage.SendUpdateAsync(new PlayerUpdateRequest { AccountId = test.AccountId, CharacterId = test.CharacterId, GearScore = 222, Async = false });
        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(test.World.PlayerUpdates.Any(u => u.HasGearScore && u.GearScore == 222), Is.True);
    }

    // A stalled peer channel must not block WorldService.UpdatePlayer or delay healthy channels past the 2 s sync timer.
    [Test]
    public void WorldLookup_BlockedChannelDoesNotBlockWorldOrHealthyChannel() {
        var test = new TestGameSession();
        test.Start();
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        var channels = new ChannelClientLookup();
        using var worldLookup = new PlayerInfoLookup(test.Storage, channels);
        var worldService = new WorldService(null!, null!, channels, worldLookup, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!);

        using var blockedGate = new ManualResetEventSlim(false);
        using var healthyReceived = new ManualResetEventSlim(false);
        using var healthyStorage = new PlayerInfoStorage(test.World);
        var healthyChannelService = new ChannelService(server, healthyStorage, test.Storage, null!, null!, null!);

        AddActiveChannel(channels, 1, new BlockedChannelClient(blockedGate));
        AddActiveChannel(channels, 2, new ForwardingChannelClient(healthyChannelService, healthyReceived));

        var worldCache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(worldLookup)!;
        PlayerInfo initial = ((PlayerInfo) test.Session.Player.Value).Clone();
        initial.Channel = 2;
        initial.GearScore = 0;
        worldCache[test.CharacterId] = initial;
        test.World.PlayerInfoWorld = req => worldService.PlayerInfo(req, null!).GetAwaiter().GetResult();
        Assert.That(healthyStorage.GetOrFetch(test.CharacterId, out _), Is.True);

        try {
            var sw = Stopwatch.StartNew();
            Task<PlayerUpdateResponse> updateTask = Task.Run(() => worldService.UpdatePlayer(new PlayerUpdateRequest {
                AccountId = test.AccountId,
                CharacterId = test.CharacterId,
                GearScore = 2472,
                Async = false,
            }, null!).GetAwaiter().GetResult());

            bool worldReturned = updateTask.Wait(TimeSpan.FromMilliseconds(200));
            Assert.That(worldReturned, Is.True, "WorldService.UpdatePlayer must not block on a stalled peer channel");

            bool deliveredToHealthy = healthyReceived.Wait(TimeSpan.FromMilliseconds(500));
            sw.Stop();
            Assert.That(deliveredToHealthy, Is.True, "Healthy channel must receive Async=false update immediately without waiting 2 s");
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500));
            Assert.That(healthyStorage.GetOrFetch(test.CharacterId, out PlayerInfo? healthyInfo), Is.True);
            Assert.That(healthyInfo!.GearScore, Is.EqualTo(2472));
        } finally {
            blockedGate.Set();
        }
    }

    // Concurrent ApplyChanged mutations on DungeonEnterLimits/ClubIds must never throw InvalidOperationException
    // while SetFields or Update(self, type, other) reads the same PlayerInfo.
    [Test]
    public void ConcurrentApplyChangedAndSetFields_NeverThrowsCollectionModified() {
        var info = new PlayerInfo(new CharacterInfo(1, 2, "Race", "", "", Gender.Male, Job.Knight, 50), "", new AchievementInfo(), [1]) {
            Channel = 1,
        };
        var exceptions = new ConcurrentQueue<Exception>();
        using var start = new Barrier(4);

        Task writer1 = Task.Run(() => {
            start.SignalAndWait();
            for (int i = 0; i < 2000; i++) {
                var req = new PlayerUpdateRequest { AccountId = 1, CharacterId = 2 };
                req.DungeonEnterLimits.Add(new DungeonEnterLimitUpdate { DungeonId = 1000 + i, Limit = (int) DungeonEnterLimit.Rookie });
                req.Clubs.Add(new ClubUpdate { Id = i });
                info.ApplyChanged(req);
            }
        });
        Task writer2 = Task.Run(() => {
            start.SignalAndWait();
            for (int i = 0; i < 2000; i++) {
                var req = new PlayerUpdateRequest { AccountId = 1, CharacterId = 2 };
                req.DungeonEnterLimits.Add(new DungeonEnterLimitUpdate { DungeonId = 10000 + i, Limit = (int) DungeonEnterLimit.Gearscore });
                req.Clubs.Add(new ClubUpdate { Id = 10000 + i });
                info.ApplyChanged(req);
            }
        });
        Task reader1 = Task.Run(() => {
            start.SignalAndWait();
            try {
                for (int i = 0; i < 3000; i++) {
                    var req = new PlayerUpdateRequest { AccountId = 1, CharacterId = 2 };
                    req.SetFields(UpdateField.All, info);
                }
            } catch (Exception ex) {
                exceptions.Enqueue(ex);
            }
        });
        Task reader2 = Task.Run(() => {
            start.SignalAndWait();
            var target = info.Clone();
            try {
                for (int i = 0; i < 3000; i++) {
                    target.Update(UpdateField.All, info);
                }
            } catch (Exception ex) {
                exceptions.Enqueue(ex);
            }
        });

        Task.WaitAll(writer1, writer2, reader1, reader2);
        Assert.That(exceptions, Is.Empty);
    }

    private sealed class SerialCheckChannelClient(
        ManualResetEventSlim firstStarted,
        ManualResetEventSlim releaseFirst,
        ManualResetEventSlim secondFinished) : ChannelClient {
        private int inFlight;
        public int MaxInFlight;
        public readonly List<int> ReceivedGearScores = [];

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            int current = Interlocked.Increment(ref inFlight);
            UpdateMax(ref MaxInFlight, current);
            int gs = request.GearScore;
            Task<PlayerUpdateResponse> answer = Task.Run(() => {
                try {
                    if (gs == 2472) {
                        firstStarted.Set();
                        releaseFirst.Wait(TimeSpan.FromSeconds(2));
                    }
                    lock (ReceivedGearScores) {
                        ReceivedGearScores.Add(gs);
                    }
                    if (gs == 0) {
                        secondFinished.Set();
                    }
                    return new PlayerUpdateResponse();
                } finally {
                    Interlocked.Decrement(ref inFlight);
                }
            });
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                answer,
                Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }

        private static void UpdateMax(ref int target, int value) {
            int initial;
            do {
                initial = Volatile.Read(ref target);
                if (value <= initial) {
                    return;
                }
            } while (Interlocked.CompareExchange(ref target, value, initial) != initial);
        }
    }

    private sealed class FastSignalChannelClient(ManualResetEventSlim gotZero) : ChannelClient {
        public readonly List<int> ReceivedGearScores = [];

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            lock (ReceivedGearScores) {
                ReceivedGearScores.Add(request.GearScore);
            }
            if (request.GearScore == 0) {
                gotZero.Set();
            }
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                Task.FromResult(new PlayerUpdateResponse()),
                Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }
    }

    // World -> channel notifications must be serialized per channel (so two rapid updates for the same player never
    // overlap or reorder on one channel) while a paused channel never delays another healthy channel.
    [Test]
    public void WorldLookup_PerChannelNotify_SerializesUpdatesWithoutDelayingOtherChannels() {
        var test = new TestGameSession();
        test.Start();
        var channels = new ChannelClientLookup();
        using var worldLookup = new PlayerInfoLookup(test.Storage, channels);
        var worldService = new WorldService(null!, null!, channels, worldLookup, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!);

        using var firstStarted = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        using var secondFinished = new ManualResetEventSlim(false);
        using var fastGotZero = new ManualResetEventSlim(false);

        var slowChannel = new SerialCheckChannelClient(firstStarted, releaseFirst, secondFinished);
        var fastChannel = new FastSignalChannelClient(fastGotZero);
        AddActiveChannel(channels, 1, slowChannel);
        AddActiveChannel(channels, 2, fastChannel);

        var worldCache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(worldLookup)!;
        PlayerInfo initial = ((PlayerInfo) test.Session.Player.Value).Clone();
        initial.Channel = 1;
        initial.GearScore = 100;
        worldCache[test.CharacterId] = initial;

        try {
            worldService.UpdatePlayer(new PlayerUpdateRequest {
                AccountId = test.AccountId,
                CharacterId = test.CharacterId,
                GearScore = 2472,
                Async = false,
            }, null!).GetAwaiter().GetResult();

            Assert.That(firstStarted.Wait(TimeSpan.FromMilliseconds(500)), Is.True, "First update should start on slow channel");

            // Queue second update while first is still in flight on Channel 1.
            worldService.UpdatePlayer(new PlayerUpdateRequest {
                AccountId = test.AccountId,
                CharacterId = test.CharacterId,
                GearScore = 0,
                Async = false,
            }, null!).GetAwaiter().GetResult();

            // Channel 2 (healthy) must receive GearScore = 0 without waiting for Channel 1.
            Assert.That(fastGotZero.Wait(TimeSpan.FromMilliseconds(500)), Is.True, "Healthy channel must not wait on slow channel");
            Assert.That(slowChannel.MaxInFlight, Is.EqualTo(1), "Second update must not overlap first on the same channel");

            releaseFirst.Set();
            Assert.That(secondFinished.Wait(TimeSpan.FromMilliseconds(500)), Is.True, "Second update should finish after first completes");
            Assert.That(slowChannel.MaxInFlight, Is.EqualTo(1));
            Assert.That(slowChannel.ReceivedGearScores, Is.EqualTo(new[] { 2472, 0 }));
            Assert.That(fastChannel.ReceivedGearScores, Is.EqualTo(new[] { 2472, 0 }));
        } finally {
            releaseFirst.Set();
        }
    }

    // FieldPlayer.SendHealth and DeathState must route through SendUpdateAsync so hits and deaths never block the
    // field thread or bypass the FIFO queue behind StatsManager.Refresh.
    [Test]
    public void FieldPlayer_SendHealthAndDeathState_DoNotBlockWhenWorldIsBlocked() {
        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        GameSession session = test.Session;

        using var storage = new PlayerInfoStorage(test.World);
        typeof(GameSession).GetProperty("PlayerInfo")!.SetValue(session, storage);

        using var hang = new ManualResetEventSlim(false);
        test.World.PlayerUpdateHang = hang;
        test.World.PlayerUpdates.Clear();

        MethodInfo sendHealth = typeof(Maple2.Server.Game.Model.FieldPlayer).GetMethod("SendHealth", Any)!;
        try {
            Task work = Task.Run(() => {
                sendHealth.Invoke(session.Player, null);
                session.Player.DeathState = DeathState.FirstDeath;
            });
            Assert.That(work.Wait(TimeSpan.FromMilliseconds(200)), Is.True,
                "FieldPlayer.SendHealth and DeathState must not block the field thread while World is stalled");
        } finally {
            hang.Set();
        }

        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(test.World.PlayerUpdates.Any(u => u.Health != null), Is.True);
        Assert.That(test.World.PlayerUpdates.Any(u => u.HasDeathState && u.DeathState == (int) DeathState.FirstDeath), Is.True);
    }

    private sealed class FlakyWorldClient(Func<PlayerUpdateRequest, CallOptions, PlayerUpdateResponse> handler) : WorldClient {
        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            Task<PlayerUpdateResponse> answer;
            try {
                answer = Task.FromResult(handler(request, options));
            } catch (Exception ex) {
                answer = Task.FromException<PlayerUpdateResponse>(ex);
            }
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                answer,
                Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }
    }

    private sealed class WarningSink(List<string> warnings) : Serilog.Core.ILogEventSink {
        public void Emit(Serilog.Events.LogEvent logEvent) {
            if (logEvent.Level == Serilog.Events.LogEventLevel.Warning) {
                lock (warnings) {
                    warnings.Add(logEvent.RenderMessage());
                }
            }
        }
    }

    // Transient RpcExceptions (Unavailable, DeadlineExceeded, Aborted, Internal) are retried up to 2 times with short
    // backoff so temporary glitches do not leave World stale; persistent failures log a warning and keep the worker alive.
    [Test]
    public void PlayerInfoStorage_RetriesTransientRpcExceptionAndLogsOnDrop() {
        int transientAttempts = 0;
        int deliveredGearScore = 0;
        int persistentAttempts = 0;
        int invalidAttempts = 0;

        var world = new FlakyWorldClient((req, _) => {
            if (req.GearScore == 1001) {
                if (Interlocked.Increment(ref transientAttempts) == 1) {
                    throw new RpcException(new Status(StatusCode.Unavailable, "blip"));
                }
                deliveredGearScore = req.GearScore;
                return new PlayerUpdateResponse();
            }
            if (req.GearScore == 1002) {
                Interlocked.Increment(ref persistentAttempts);
                throw new RpcException(new Status(StatusCode.DeadlineExceeded, "still down"));
            }
            if (req.GearScore == 1003) {
                Interlocked.Increment(ref invalidAttempts);
                throw new RpcException(new Status(StatusCode.InvalidArgument, "bad"));
            }
            deliveredGearScore = req.GearScore;
            return new PlayerUpdateResponse();
        });

        var warnings = new List<string>();
        using var storage = new PlayerInfoStorage(world);
        typeof(PlayerInfoStorage).GetField("logger", Any)!.SetValue(
            storage,
            new LoggerConfiguration().WriteTo.Sink(new WarningSink(warnings)).CreateLogger());

        // 1. Fails once with Unavailable -> succeeds on retry.
        storage.SendUpdateAsync(new PlayerUpdateRequest { AccountId = 1, CharacterId = 2, GearScore = 1001, Async = false });
        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(transientAttempts, Is.EqualTo(2));
        Assert.That(deliveredGearScore, Is.EqualTo(1001));

        // 2. Persistently fails -> 1 initial + 2 retries, logs warning, drops cleanly.
        storage.SendUpdateAsync(new PlayerUpdateRequest { AccountId = 1, CharacterId = 2, GearScore = 1002, Async = false });
        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(persistentAttempts, Is.EqualTo(3));
        Assert.That(warnings.Any(w => w.Contains("DeadlineExceeded") && w.Contains("2")), Is.True);

        // 3. Non-transient InvalidArgument -> no retry, logs warning.
        storage.SendUpdateAsync(new PlayerUpdateRequest { AccountId = 1, CharacterId = 2, GearScore = 1003, Async = false });
        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(invalidAttempts, Is.EqualTo(1));
        Assert.That(warnings.Any(w => w.Contains("InvalidArgument")), Is.True);

        // 4. Subsequent update still succeeds (worker survived).
        storage.SendUpdateAsync(new PlayerUpdateRequest { AccountId = 1, CharacterId = 2, GearScore = 1004, Async = false });
        Assert.That(storage.Flush(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(deliveredGearScore, Is.EqualTo(1004));
    }

    private sealed class CancellableInFlightWorldClient(ManualResetEventSlim started) : WorldClient {
        public CancellationToken ObservedToken;
        public bool CancelledByToken;

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            ObservedToken = options.CancellationToken;
            started.Set();
            Task<PlayerUpdateResponse> answer = WaitForCancelAsync(options.CancellationToken);
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                answer,
                Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }

        private async Task<PlayerUpdateResponse> WaitForCancelAsync(CancellationToken ct) {
            try {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return new PlayerUpdateResponse();
            } catch (OperationCanceledException) {
                CancelledByToken = true;
                throw;
            }
        }
    }

    // Dispose must cancel an in-flight UpdatePlayerAsync via its CancellationToken, join the worker cleanly,
    // be idempotent on repeated calls, and never throw ObjectDisposedException on subsequent SendUpdateAsync/Flush.
    [Test]
    public void PlayerInfoStorage_Dispose_CancelsInFlightRpcIsIdempotentAndSafeAfterDispose() {
        using var started = new ManualResetEventSlim(false);
        var world = new CancellableInFlightWorldClient(started);
        var storage = new PlayerInfoStorage(world);

        storage.SendUpdateAsync(new PlayerUpdateRequest { AccountId = 1, CharacterId = 2, GearScore = 999, Async = false });
        Assert.That(started.Wait(TimeSpan.FromMilliseconds(500)), Is.True);

        var sw = Stopwatch.StartNew();
        Assert.DoesNotThrow(() => storage.Dispose());
        sw.Stop();

        Assert.That(world.ObservedToken.CanBeCanceled, Is.True, "UpdatePlayerAsync must receive the dispose cancellation token");
        Assert.That(world.ObservedToken.IsCancellationRequested, Is.True);
        Assert.That(world.CancelledByToken, Is.True);
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500));

        Assert.DoesNotThrow(() => storage.Dispose());
        Assert.DoesNotThrow(() => storage.SendUpdateAsync(new PlayerUpdateRequest { AccountId = 1, CharacterId = 2, GearScore = 1000, Async = false }));
        Assert.DoesNotThrow(() => storage.Flush(TimeSpan.FromMilliseconds(200)));
    }
}
