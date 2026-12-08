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
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using ModelItem = Maple2.Model.Game.Item;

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
                w.WriteByte((byte) EquipSlot.RH);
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
}
