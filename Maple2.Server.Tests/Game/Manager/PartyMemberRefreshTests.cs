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
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets.Helper;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Tests.Game.Packets;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using GamePartyManager = Maple2.Server.Game.Manager.PartyManager;
using ModelItem = Maple2.Model.Game.Item;

namespace Maple2.Server.Tests.Game.Manager;

// End-to-end party member snapshot refresh across World (PlayerInfoLookup) and Game (ChannelService ->
// PlayerInfoStorage -> PartyManager -> DungeonManager): equipping gear, leveling up, or changing job after login
// updates cached member info and dungeon enter limits immediately, sends Party update packets matching
// CPartyManager::OnParty (partymanager.cpp:447, 1196, 1215, 1234), and lets party dungeon entry succeed without relog.
public class PartyMemberRefreshTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int GearScoreRoom = 23048003;
    private const int MinLevelRoom = 23048004;
    private const int WeaponRoom = 23048005;
    private const int PartyId = 7;

    private TestGameSession leaderTest = null!;
    private TestGameSession memberTest = null!;
    private ChannelService channel = null!;
    private PlayerInfoLookup worldPlayerLookup = null!;
    private WorldService worldService = null!;
    private PlayerInfoStorage sharedPlayerInfo = null!;
    private ItemEquipHandler equipHandler = null!;
    private PartyHandler leaderPartyHandler = null!;
    private PartyHandler memberPartyHandler = null!;
    private PartyInfo party = null!;

    private GameSession leader => leaderTest.Session;
    private GameSession member => memberTest.Session;

    private sealed class ForwardingChannelClient(ChannelService service) : ChannelClient {
        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) {
            return service.UpdatePlayer(request, null!).GetAwaiter().GetResult();
        }

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            PlayerUpdateResponse res = service.UpdatePlayer(request, null!).GetAwaiter().GetResult();
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                System.Threading.Tasks.Task.FromResult(res),
                System.Threading.Tasks.Task.FromResult(new Grpc.Core.Metadata()),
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

    private static DungeonRoomTable TestRooms() {
        DungeonRoomMetadata gearRoom = TestGameSession.DungeonRoom(GearScoreRoom, 90000301);
        gearRoom = gearRoom with { Limit = gearRoom.Limit with { MinLevel = 1, GearScore = 500, MaxUserCount = 10 } };

        DungeonRoomMetadata levelRoom = TestGameSession.DungeonRoom(MinLevelRoom, 90000302);
        levelRoom = levelRoom with { Limit = levelRoom.Limit with { MinLevel = 50, GearScore = 0, MaxUserCount = 10 } };

        DungeonRoomMetadata weaponRoom = TestGameSession.DungeonRoom(WeaponRoom, 90000303);
        weaponRoom = weaponRoom with { Limit = weaponRoom.Limit with { MinLevel = 1, GearScore = 0, EquippedRecommendedWeapon = true, MaxUserCount = 10 } };

        return new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> {
            [GearScoreRoom] = gearRoom,
            [MinLevelRoom] = levelRoom,
            [WeaponRoom] = weaponRoom,
        });
    }

    private static ItemMetadata BladeMetadata(int id, int gearScore) {
        ItemMetadata meta = TestGameSession.Metadata(id, EquipSlot.RH, type: 1, slotMax: 1);
        return meta with {
            Property = meta.Property with { GearScore = gearScore, Rank = 5, Type = 1 },
            Limit = meta.Limit with { Level = 1 },
        };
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

    private static JobTable TestJobTable() {
        var none = new JobTable.Tutorial(0, 0, 0, [], [], [], []);
        var empty = new Dictionary<SkillRank, JobTable.Skill[]> {
            [SkillRank.Basic] = [],
            [SkillRank.Awakening] = [],
        };
        return new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(none, empty, []),
            [JobCode.RuneBlader] = new(none, empty, []),
        });
    }

    private void StartPair(short leaderLevel = 50, short memberLevel = 50, Job leaderJob = Job.RuneBlader, Job memberJob = Job.RuneBlader,
                           Action<TestGameSession, TestGameSession>? beforeStart = null) {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        leaderTest = new TestGameSession(options);
        memberTest = new TestGameSession(options);

        var initialRooms = new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> {
            [GearScoreRoom] = TestGameSession.DungeonRoom(GearScoreRoom, 90000301),
            [MinLevelRoom] = TestGameSession.DungeonRoom(MinLevelRoom, 90000302),
            [WeaponRoom] = TestGameSession.DungeonRoom(WeaponRoom, 90000303),
        });
        foreach (TestGameSession test in new[] { leaderTest, memberTest }) {
            test.AddMap(TestGameSession.Map(2000023));
            test.SetTable(initialRooms);
            test.SetTable(new SetItemTable(new Dictionary<int, SetItemTable.Entry>()));
            test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
            test.SetTable(TestJobTable());
            test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        }
        beforeStart?.Invoke(leaderTest, memberTest);

        var rooms = TestRooms();
        var userStats = TestUserStats();
        foreach (TestGameSession test in new[] { leaderTest, memberTest }) {
            test.Start();
            test.EnterMap(TestGameSession.Map(2000023));
            test.SetTable(rooms);
            GameSession s = test.Session;
            typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(s.Player, s.Field);
            s.Ride = new RideManager(s);
            typeof(ConfigManager).GetField("session", Any)!.SetValue(s.Config, s);
            typeof(ConfigManager).GetField("statAttributes", Any)!.SetValue(s.Config, new StatAttributes(new Dictionary<string, int>()));
            typeof(ConfigManager).GetField("skillPoints", Any)!.SetValue(s.Config, new SkillPoint());
            typeof(ConfigManager).GetField("hotBars", Any)!.SetValue(s.Config, new List<HotBar>());
            typeof(ConfigManager).GetField(nameof(ConfigManager.Skill))!.SetValue(s.Config, new SkillManager(s, new SkillBook()));
            s.Stats = new StatsManager(s.Player, userStats);
        }

        leader.Player.Value.Character.Level = leaderLevel;
        leader.Player.Value.Character.Job = leaderJob;
        member.Player.Value.Character.Level = memberLevel;
        member.Player.Value.Character.Job = memberJob;
        foreach (TestGameSession test in new[] { leaderTest, memberTest }) {
            test.Session.Stats.Refresh();
        }

        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        var sessions = new ConcurrentDictionary<long, GameSession>();
        sessions[leader.CharacterId] = leader;
        sessions[member.CharacterId] = member;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);

        var channels = new ChannelClientLookup();
        worldPlayerLookup = new PlayerInfoLookup(leaderTest.Storage, channels);
        worldService = new WorldService(null!, null!, channels, worldPlayerLookup, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!);

        // Both sessions share one channel PlayerInfoStorage wired to the real WorldService and ChannelService.
        sharedPlayerInfo = new PlayerInfoStorage(leaderTest.World);
        channel = new ChannelService(server, sharedPlayerInfo, leaderTest.Storage, null!, null!, null!);
        AddActiveChannel(channels, 1, new ForwardingChannelClient(channel));

        // Seed World PlayerInfoLookup with initial login snapshots (low gear score / login limits).
        var worldCache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(worldPlayerLookup)!;
        foreach (TestGameSession test in new[] { leaderTest, memberTest }) {
            GameSession s = test.Session;
            typeof(GameSession).GetProperty("PlayerInfo")!.SetValue(s, sharedPlayerInfo);
            s.Dungeon.UpdateDungeonEnterLimit();

            PlayerInfo snapshot = ((PlayerInfo) s.Player.Value).Clone();
            snapshot.Channel = 1;
            snapshot.GearScore = s.Stats.Values.GearScore;
            worldCache[s.CharacterId] = snapshot;

            test.World.PlayerInfoWorld = req => worldService.PlayerInfo(req, null!).GetAwaiter().GetResult();
            test.World.PlayerUpdateWorld = req => worldService.UpdatePlayer(req, null!).GetAwaiter().GetResult();
            test.World.PartyWorld = HandlePartyWorld;
            test.World.FieldWorld = req => new FieldResponse { RoomId = 9001 };

            using (GameStorage.Request db = test.Storage.Context()) {
                s.Buddy = new BuddyManager(db, s);
            }
            s.Party = new GamePartyManager(test.World, s);
            test.TakeSent();
            test.World.FieldRequests.Clear();
        }

        equipHandler = new ItemEquipHandler();
        leaderPartyHandler = new PartyHandler { World = leaderTest.World, ServerTableMetadata = leaderTest.ServerTableMetadata };
        memberPartyHandler = new PartyHandler { World = memberTest.World, ServerTableMetadata = memberTest.ServerTableMetadata };

        // Form a party of leader + member.
        leaderPartyHandler.Handle(leader, TestGameSession.Packet(w => {
            w.WriteByte(1);
            w.WriteUnicodeString(member.PlayerName);
        }));
        memberPartyHandler.Handle(member, TestGameSession.Packet(w => {
            w.WriteByte(2);
            w.WriteUnicodeString(leader.PlayerName);
            w.WriteByte((byte) PartyInviteResponse.Accept);
            w.WriteInt(PartyId);
        }));

        leaderTest.TakeSent();
        memberTest.TakeSent();
        leaderTest.World.FieldRequests.Clear();
    }

    [TearDown]
    public void TearDown() {
        sharedPlayerInfo?.Dispose();
        worldPlayerLookup?.Dispose();
    }

    private void FlushSync() {
        Assert.That(sharedPlayerInfo.Flush(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(worldPlayerLookup.Flush(TimeSpan.FromSeconds(2)), Is.True);
    }

    private PartyResponse HandlePartyWorld(PartyRequest request) {
        switch (request.PartyCase) {
            case PartyRequest.PartyOneofCase.Create:
                party = new PartyInfo {
                    Id = PartyId,
                    LeaderAccountId = leader.AccountId,
                    LeaderCharacterId = request.RequestorId,
                    LeaderName = leader.PlayerName,
                    CreationTime = 1000,
                };
                party.Members.Add(new PartyInfo.Types.Member { CharacterId = request.RequestorId, JoinTime = 1000 });
                return new PartyResponse { Party = party };
            case PartyRequest.PartyOneofCase.Invite: {
                var invite = new Maple2.Server.Channel.Service.PartyRequest {
                    PartyId = request.Invite.PartyId,
                    Invite = new Maple2.Server.Channel.Service.PartyRequest.Types.Invite {
                        SenderId = leader.CharacterId,
                        SenderName = leader.PlayerName,
                    },
                };
                invite.ReceiverIds.Add(request.Invite.ReceiverId);
                return new PartyResponse {
                    PartyId = request.Invite.PartyId,
                    Error = channel.Party(invite, null!).GetAwaiter().GetResult().Error,
                };
            }
            case PartyRequest.PartyOneofCase.RespondInvite: {
                var add = new Maple2.Server.Channel.Service.PartyRequest {
                    PartyId = PartyId,
                    AddMember = new Maple2.Server.Channel.Service.PartyRequest.Types.AddMember {
                        CharacterId = request.RequestorId,
                        JoinTime = 2000,
                    },
                };
                add.ReceiverIds.Add(party.Members.Select(m => m.CharacterId));
                channel.Party(add, null!).GetAwaiter().GetResult();
                party.Members.Add(new PartyInfo.Types.Member { CharacterId = request.RequestorId, JoinTime = 2000 });
                return new PartyResponse { Party = party };
            }
            default:
                return new PartyResponse();
        }
    }

    // Reads Party mode 0x0C (OnPartyMemberInfoUpdate, partymanager.cpp:1215) using the client's Unk_UserProxy reader
    // layout (userproxy.cpp:1368) and returns key requirement fields to assert exact wire layout and values.
    private static (long CharId, short Level, JobCode JobCode, Job Job, int GearScore) ReadPartyMemberUpdate(byte[] packet) {
        var reader = new ByteReader(packet, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Party));
        byte mode = reader.ReadByte();
        Assert.That(mode, Is.EqualTo(0x0C).Or.EqualTo(0x0D));
        long targetCharId = reader.ReadLong();
        reader.ReadLong(); // accountId
        long proxyCharId = reader.ReadLong();
        Assert.That(proxyCharId, Is.EqualTo(targetCharId));
        reader.ReadUnicodeString(); // name
        reader.ReadByte(); // gender
        reader.ReadByte(); // gm grade
        reader.ReadLong(); // accountId
        reader.ReadInt(); // 1
        reader.ReadInt(); // mapId
        reader.ReadInt(); // mapId
        reader.ReadInt(); // roomId
        short level = reader.ReadShort(); // m_34
        reader.ReadShort(); // channel
        var jobCode = (JobCode) reader.ReadInt(); // m_3c
        var job = (Job) reader.ReadInt(); // m_40
        reader.ReadInt(); // totalHp
        reader.ReadInt(); // currentHp
        reader.ReadShort(); // deathState
        reader.ReadLong();
        reader.ReadLong();
        reader.ReadLong();
        reader.ReadInt();
        reader.ReadFloat();
        reader.ReadFloat();
        reader.ReadFloat();
        int gearScore = reader.ReadInt(); // m_d0
        // Consume remainder to verify packet length matches client reader to the last byte.
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadLong();
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadLong(); // guildId
        reader.ReadUnicodeString(); // guildName
        reader.ReadUnicodeString(); // motto
        reader.ReadUnicodeString(); // picture
        byte clubs = reader.ReadByte();
        for (int i = 0; i < clubs; i++) {
            if (reader.ReadBool()) {
                reader.ReadLong();
                reader.ReadUnicodeString();
            }
        }
        reader.ReadByte();
        for (int i = 0; i < 12; i++) {
            reader.ReadInt();
        }
        UserProxyLayoutTests.ReadPlatform(reader, Target.LOCALE);
        int setCount = reader.ReadInt();
        for (int i = 0; i < setCount; i++) {
            reader.ReadLong();
        }
        reader.ReadByte();
        reader.ReadBool();
        reader.ReadLong();
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadLong();
        reader.ReadInt();
        reader.ReadLong();
        int c1 = reader.ReadInt();
        for (int i = 0; i < c1; i++) {
            reader.ReadLong();
        }
        int c2 = reader.ReadInt();
        for (int i = 0; i < c2; i++) {
            reader.ReadLong();
        }
        reader.ReadShort();
        reader.ReadLong();
        Assert.That(reader.Position, Is.EqualTo(packet.Length));
        return (targetCharId, level, jobCode, job, gearScore);
    }

    // Reads Party mode 0x0E (OnPartyMemberCounters, partymanager.cpp:1234).
    private static (long CharId, Dictionary<int, DungeonEnterLimit> Limits) ReadPartyDungeonInfo(byte[] packet) {
        var reader = new ByteReader(packet, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.Party));
        Assert.That(reader.ReadByte(), Is.EqualTo(0x0E));
        long charId = reader.ReadLong();
        int count = reader.ReadInt();
        var limits = new Dictionary<int, DungeonEnterLimit>();
        for (int i = 0; i < count; i++) {
            int roomId = reader.ReadInt();
            var limit = reader.Read<DungeonEnterLimit>();
            limits[roomId] = limit;
        }
        Assert.That(reader.Position, Is.EqualTo(packet.Length));
        return (charId, limits);
    }

    // A member equips gear after login: without waiting for World's 2-second batch timer or relogging, World's
    // PlayerInfo, the leader's PartyMember snapshot, and the leader's Party update packets reflect the new gear score
    // and cleared dungeon limit, and party dungeon entry succeeds immediately.
    [Test]
    public void MemberEquipsGearAfterLogin_DungeonEntryAndPartyPacketsSeeNewGearScoreImmediately() {
        ModelItem leaderWeapon = null!;
        ModelItem memberWeapon = null!;
        StartPair(beforeStart: (lt, mt) => {
            leaderWeapon = lt.Store(BladeMetadata(15400001, 2000));
            memberWeapon = mt.Store(BladeMetadata(15400002, 2000));
        });

        // Before equipping, party dungeon entry is blocked by Gearscore.
        leader.Dungeon.CreateDungeonRoom(GearScoreRoom, withParty: true);
        Assert.That(leaderTest.World.FieldRequests, Is.Empty);
        byte[] refuse = leaderTest.TakeSent().Single(p => TestGameSession.Op(p) == SendOp.FieldEntrance);
        Assert.That(refuse, Is.EqualTo(FieldEntrancePacket.Error(GearScoreRoom, DungeonEnterLimit.Gearscore).ToArray()));

        // Both players equip their weapons after login.
        equipHandler.Handle(leader, TestGameSession.Packet(w => {
            w.WriteByte(0);
            w.WriteLong(leaderWeapon.Uid);
            w.WriteSlot(EquipSlot.RH);
            w.WriteByte(0);
        }));
        FlushSync();
        leaderTest.TakeSent();
        equipHandler.Handle(member, TestGameSession.Packet(w => {
            w.WriteByte(0);
            w.WriteLong(memberWeapon.Uid);
            w.WriteSlot(EquipSlot.RH);
            w.WriteByte(0);
        }));
        FlushSync();

        int expectedGearScore = member.Stats.Values.GearScore;
        Assert.That(expectedGearScore, Is.GreaterThanOrEqualTo(500));

        // World cache and leader's party member cache are updated immediately.
        Assert.That(worldPlayerLookup.TryGet(member.CharacterId, out PlayerInfo? worldMember), Is.True);
        Assert.That(worldMember!.GearScore, Is.EqualTo(expectedGearScore));
        Assert.That(worldMember.DungeonEnterLimits[GearScoreRoom], Is.EqualTo(DungeonEnterLimit.Rookie));

        PartyMember cachedMember = leader.Party.Party!.Members[member.CharacterId];
        Assert.That(cachedMember.Info.GearScore, Is.EqualTo(expectedGearScore));
        Assert.That(cachedMember.Info.DungeonEnterLimits[GearScoreRoom], Is.EqualTo(DungeonEnterLimit.Rookie));

        // Leader received Party member update (with exact client layout + new gear score) and dungeon counter update.
        byte[][] partyPackets = leaderTest.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Party).ToArray();
        byte[][] memberUpdates = partyPackets.Where(p => p[2] is 0x0C or 0x0D).ToArray();
        byte[][] dungeonUpdates = partyPackets.Where(p => p[2] == 0x0E).ToArray();
        Assert.That(memberUpdates, Has.Length.EqualTo(1));
        Assert.That(dungeonUpdates, Has.Length.EqualTo(1));

        var parsedMember = ReadPartyMemberUpdate(memberUpdates[0]);
        Assert.That(parsedMember.CharId, Is.EqualTo(member.CharacterId));
        Assert.That(parsedMember.GearScore, Is.EqualTo(expectedGearScore));

        var parsedLimits = ReadPartyDungeonInfo(dungeonUpdates[0]);
        Assert.That(parsedLimits.CharId, Is.EqualTo(member.CharacterId));
        Assert.That(parsedLimits.Limits[GearScoreRoom], Is.EqualTo(DungeonEnterLimit.Rookie));

        // Party dungeon entry now succeeds immediately with no relogin.
        leader.Dungeon.CreateDungeonRoom(GearScoreRoom, withParty: true);
        Assert.That(leaderTest.World.FieldRequests.Any(r => r.CreateDungeon?.DungeonId == GearScoreRoom), Is.True);
        Assert.That(leaderTest.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.FieldEntrance), Is.Empty);
    }

    // Two updates of one member reach the party's listener on different threads at the same time (the gear score
    // update and the dungeon limit update of one equip). Each one compared the limits with the table before its own
    // update, so both saw the change and the leader got the dungeon counters twice.
    [Test]
    public void TwoUpdatesAtOnce_SendTheChangedDungeonLimitsOnce() {
        StartPair();
        Assert.That(worldPlayerLookup.TryGet(member.CharacterId, out PlayerInfo? worldMember), Is.True);
        PartyMember cached = leader.Party.Party!.Members[member.CharacterId];
        MethodInfo syncUpdate = typeof(GamePartyManager).GetMethod("SyncUpdate", Any)!;
        var before = new Dictionary<int, DungeonEnterLimit> { [GearScoreRoom] = DungeonEnterLimit.Gearscore };
        lock (worldMember!) {
            worldMember.DungeonEnterLimits = new Dictionary<int, DungeonEnterLimit> { [GearScoreRoom] = DungeonEnterLimit.Rookie };
        }
        leaderTest.TakeSent();

        int doubled = 0;
        const int Rounds = 2000;
        for (int round = 0; round < Rounds; round++) {
            cached.Info.DungeonEnterLimits = new Dictionary<int, DungeonEnterLimit>(before);
            using var gate = new Barrier(2);
            var token = CancellationToken.None;
            Task[] updates = Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() => {
                gate.SignalAndWait();
                syncUpdate.Invoke(leader.Party, [token, member.CharacterId, UpdateField.Dungeon, worldMember]);
            }, TaskCreationOptions.LongRunning)).ToArray();
            Task.WaitAll(updates);
            int sent = leaderTest.TakeSent().Count(p => TestGameSession.Op(p) == SendOp.Party && p[2] == 0x0E);
            Assert.That(sent, Is.GreaterThanOrEqualTo(1));
            if (sent > 1) {
                doubled++;
            }
        }
        Assert.That(doubled, Is.Zero, $"{doubled} of {Rounds} changes were sent twice");
    }

    // A member levels up after login: World's PlayerInfo, the leader's PartyMember snapshot, and the leader's Party
    // update packets reflect the new level immediately, and a level-gated party dungeon succeeds without relog.
    [Test]
    public void MemberLevelsUpAfterLogin_DungeonEntryAndPartyPacketsSeeNewLevelImmediately() {
        StartPair(leaderLevel: 50, memberLevel: 10);

        leader.Dungeon.CreateDungeonRoom(MinLevelRoom, withParty: true);
        Assert.That(leaderTest.World.FieldRequests, Is.Empty);
        Assert.That(leaderTest.TakeSent().Select(Convert.ToHexString),
            Does.Contain(Convert.ToHexString(FieldEntrancePacket.Error(MinLevelRoom, DungeonEnterLimit.MinLevel).ToArray())));

        // Level up via ExperienceManager (enough exp from level 10 to reach level 50).
        var expTable = new Dictionary<int, long>();
        for (int lv = 1; lv < 50; lv++) {
            expTable[lv] = 100;
        }
        memberTest.SetServerTable(member.ServerTableMetadata.ConstantsTable with { characterMaxLevel = 70 });
        memberTest.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), expTable));
        leaderTest.World.PlayerUpdates.Clear();
        member.Exp.AddExp(100 * 40);
        FlushSync();

        Assert.That(member.Player.Value.Character.Level, Is.EqualTo(50));
        Assert.That(worldPlayerLookup.TryGet(member.CharacterId, out PlayerInfo? worldMember), Is.True);
        Assert.That(worldMember!.Level, Is.EqualTo(50));
        Assert.That(leader.Party.Party!.Members[member.CharacterId].Info.Level, Is.EqualTo(50));

        // Level update must be sent before DungeonEnterLimits update (matching mode 0x0C before mode 0x0E).
        int levelRpcIndex = leaderTest.World.PlayerUpdates.FindIndex(u => u.CharacterId == member.CharacterId && u.HasLevel && u.Level == 50);
        int limitRpcIndex = leaderTest.World.PlayerUpdates.FindIndex(u => u.CharacterId == member.CharacterId && u.DungeonEnterLimits.Count > 0);
        Assert.That(levelRpcIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(limitRpcIndex, Is.GreaterThan(levelRpcIndex));

        byte[][] partyPackets = leaderTest.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Party).ToArray();
        int levelPacketIndex = Array.FindIndex(partyPackets, p => p[2] is 0x0C or 0x0D);
        int limitPacketIndex = Array.FindIndex(partyPackets, p => p[2] == 0x0E);
        Assert.That(levelPacketIndex, Is.GreaterThanOrEqualTo(0));
        Assert.That(limitPacketIndex, Is.GreaterThan(levelPacketIndex));
        Assert.That(ReadPartyMemberUpdate(partyPackets[levelPacketIndex]).Level, Is.EqualTo(50));
        Assert.That(ReadPartyDungeonInfo(partyPackets[limitPacketIndex]).Limits[MinLevelRoom], Is.EqualTo(DungeonEnterLimit.Rookie));

        leader.Dungeon.CreateDungeonRoom(MinLevelRoom, withParty: true);
        Assert.That(leaderTest.World.FieldRequests.Any(r => r.CreateDungeon?.DungeonId == MinLevelRoom), Is.True);
    }

    // A member changes job after login (SkillManager.AdvanceJob): previously no Job PlayerUpdateRequest was ever sent.
    // World's PlayerInfo, the leader's PartyMember snapshot, and the leader's Party update packet now reflect the new
    // job immediately, and a recommended-weapon dungeon check passes without relog.
    [Test]
    public void MemberChangesJobAfterLogin_WorldAndPartyReceiveNewJobImmediately() {
        StartPair(leaderJob: Job.RuneBlader, memberJob: Job.Newbie, beforeStart: (lt, mt) => {
            lt.Store(BladeMetadata(15400001, 1000), group: ItemGroup.Gear, slot: EquipSlot.RH);
            mt.Store(BladeMetadata(15400002, 1000), group: ItemGroup.Gear, slot: EquipSlot.RH);
        });

        // Member is Newbie holding a Blade -> blocked by RecommendedWeapon.
        leader.Dungeon.CreateDungeonRoom(WeaponRoom, withParty: true);
        Assert.That(leaderTest.World.FieldRequests, Is.Empty);
        Assert.That(leaderTest.TakeSent().Select(Convert.ToHexString),
            Does.Contain(Convert.ToHexString(FieldEntrancePacket.Error(WeaponRoom, DungeonEnterLimit.RecommendedWeapon).ToArray())));

        member.Config.Skill.AdvanceJob(Job.RuneBlader);
        FlushSync();

        Assert.That(worldPlayerLookup.TryGet(member.CharacterId, out PlayerInfo? worldMember), Is.True);
        Assert.That(worldMember!.Job, Is.EqualTo(Job.RuneBlader));
        Assert.That(leader.Party.Party!.Members[member.CharacterId].Info.Job, Is.EqualTo(Job.RuneBlader));

        byte[][] partyPackets = leaderTest.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Party).ToArray();
        byte[]? jobUpdate = partyPackets.LastOrDefault(p => p[2] is 0x0C or 0x0D);
        Assert.That(jobUpdate, Is.Not.Null);
        var parsed = ReadPartyMemberUpdate(jobUpdate!);
        Assert.That(parsed.JobCode, Is.EqualTo(JobCode.RuneBlader));
        Assert.That(parsed.Job, Is.EqualTo(Job.RuneBlader));

        leader.Dungeon.CreateDungeonRoom(WeaponRoom, withParty: true);
        Assert.That(leaderTest.World.FieldRequests.Any(r => r.CreateDungeon?.DungeonId == WeaponRoom), Is.True);
    }

    // GameSession.WorldUpdate carries the live Stats.Values.GearScore (not 0), and PartyManager.SyncUpdate sends
    // mode 0x13 (UpdateStats) for Health|Death and mode 0x0E alone (no redundant mode 0x0C) for Dungeon-only updates.
    [Test]
    public void WorldUpdateCarriesLiveGearScore_AndPartySyncUpdatePicksRightModes() {
        StartPair(beforeStart: (lt, _) => {
            lt.Store(BladeMetadata(15400001, 2000), group: ItemGroup.Gear, slot: EquipSlot.RH);
        });
        leader.Stats.Refresh();
        Assert.That(leader.Stats.Values.GearScore, Is.GreaterThan(0));

        MethodInfo worldUpdate = typeof(GameSession).GetMethod("WorldUpdate", Any)!;
        var req = (PlayerUpdateRequest) worldUpdate.Invoke(leader, null)!;
        Assert.That(req.GearScore, Is.EqualTo(leader.Stats.Values.GearScore));

        // Health | Death together sends mode 0x13 (UpdateStats) + mode 0x12 (Tombstone), not mode 0x0C.
        MethodInfo sync = typeof(GamePartyManager).GetMethod("SyncUpdate", Any)!;
        PartyMember cached = leader.Party.Party!.Members[member.CharacterId];
        leaderTest.TakeSent();

        PlayerInfo dead = cached.Info.Clone();
        dead.CurrentHp = 0;
        dead.DeathState = DeathState.FirstDeath;
        sync.Invoke(leader.Party, [System.Threading.CancellationToken.None, member.CharacterId, UpdateField.Health | UpdateField.Death, dead]);
        byte[] healthDeathModes = leaderTest.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Party).Select(p => p[2]).ToArray();
        Assert.That(healthDeathModes, Is.EqualTo(new byte[] { 0x13, 0x12 }));

        // Dungeon-only change sends mode 0x0E alone, without a redundant full member update (0x0C).
        PlayerInfo limits = cached.Info.Clone();
        limits.DungeonEnterLimits[GearScoreRoom] = DungeonEnterLimit.Rookie;
        sync.Invoke(leader.Party, [System.Threading.CancellationToken.None, member.CharacterId, UpdateField.Dungeon, limits]);
        byte[] dungeonModes = leaderTest.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Party).Select(p => p[2]).ToArray();
        Assert.That(dungeonModes, Is.EqualTo(new byte[] { 0x0E }));
    }

    // World may send the gear score first and the health with the new dungeon limits after it, as one update. That one
    // was answered with the full member packet again.
    [Test]
    public void HealthAndDungeonLimitsInOneUpdate_SendNoFullMemberPacket() {
        StartPair();
        MethodInfo sync = typeof(GamePartyManager).GetMethod("SyncUpdate", Any)!;
        PartyMember cached = leader.Party.Party!.Members[member.CharacterId];
        leaderTest.TakeSent();

        byte[] Modes(UpdateField type, Action<PlayerInfo> change) {
            PlayerInfo info = cached.Info.Clone();
            change(info);
            sync.Invoke(leader.Party, [CancellationToken.None, member.CharacterId, type, info]);
            return leaderTest.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Party).Select(p => p[2]).ToArray();
        }

        byte[] both = Modes(UpdateField.Health | UpdateField.Dungeon, info => {
            info.CurrentHp--;
            info.DungeonEnterLimits[GearScoreRoom] = DungeonEnterLimit.Rookie;
        });
        byte[] withGear = Modes(UpdateField.GearScore | UpdateField.Health | UpdateField.Dungeon, info => {
            info.GearScore++;
            info.DungeonEnterLimits[GearScoreRoom] = DungeonEnterLimit.Gearscore;
        });

        Assert.Multiple(() => {
            Assert.That(both, Is.EqualTo(new byte[] { 0x13, 0x0E }), "health and dungeon limits");
            Assert.That(withGear, Has.Length.EqualTo(2));
            Assert.That(withGear[0], Is.AnyOf((byte) 0x0C, (byte) 0x0D), "a gear score takes the full member packet");
            Assert.That(withGear[1], Is.EqualTo(0x0E));
        });
    }
}
