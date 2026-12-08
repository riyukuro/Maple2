using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Club;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using GameClubManager = Maple2.Server.Game.Manager.ClubManager;
using GamePartyManager = Maple2.Server.Game.Manager.PartyManager;

namespace Maple2.Server.Tests.Game.Manager;

// Sweep of other party/group/guild/club/cache readers of PlayerInfo:
// - PartyHandler.LowestMember and SearchDungeonMatch must use live own level/gear score/dungeon limits.
// - PlayerInfoStorage.ReceiveUpdate on a cold cache must not wipe ClubIds or notify unrelated fields.
// - ConfigManager.UpdatePremiumTime must update World/channel PlayerInfo immediately for BlackMarket/VIP readers.
// - ClubManager.SyncUpdate must mask UpdateField.Club before selecting UpdateMemberMap vs UpdateMember.
public class CachedMemberSweepTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int RoomId = 23048010;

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

    // PartyHandler.LowestMember (solo and party) and SearchDungeonMatch must read the caller's live level,
    // gear score, and DungeonEnterLimits instead of stale cached self snapshots.
    [Test]
    public void PartyMatchmaking_LowestMemberAndSearchDungeonMatch_UseLiveSelfStatsAndLimits() {
        var test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(RoomId, 90000310);
        room = room with {
            GroupType = DungeonGroupType.normal,
            UseRandomMatch = true,
            Limit = room.Limit with { MinLevel = 50, GearScore = 500, MinUserCount = 1, MaxUserCount = 4 },
        };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [RoomId] = room }));
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        GameSession session = test.Session;

        // Seed stale cache for self: level 10, gear score 0, stale DungeonId, dungeon limit Gearscore.
        test.World.AddPlayer(session.AccountId, session.CharacterId, session.PlayerName);
        test.World.Players[session.CharacterId].Level = 10;
        test.World.Players[session.CharacterId].GearScore = 0;
        test.World.Players[session.CharacterId].Channel = 1;
        test.World.Players[session.CharacterId].DungeonId = RoomId;
        test.World.Players[session.CharacterId].DungeonEnterLimits.Add(new DungeonEnterLimitUpdate {
            DungeonId = RoomId,
            Limit = (int) DungeonEnterLimit.Gearscore,
        });
        Assert.That(session.PlayerInfo.GetOrFetch(session.CharacterId, out _), Is.True);

        // Live session has level 60, gear score 3000, and Rookie enter limit.
        session.Player.Value.Character.Level = 60;
        session.Stats.Values.GearScore = 3000;
        session.Player.Value.Character.DungeonEnterLimits[RoomId] = DungeonEnterLimit.Rookie;

        MethodInfo lowestMember = typeof(PartyHandler).GetMethod("LowestMember", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        session.Party = new GamePartyManager(test.World, session);

        // Solo check: must use live (60, 3000), not cached (10, 0).
        var solo = ((short Level, int GearScore)) lowestMember.Invoke(null, [session])!;
        Assert.That(solo, Is.EqualTo(((short) 60, 3000)));

        // Party check: self clone in Party.Members is stale, other member is fresh (60, 3000, Rookie).
        long otherId = session.CharacterId + 99;
        test.World.AddPlayer(session.AccountId + 99, otherId, "Other");
        test.World.Players[otherId].Level = 60;
        test.World.Players[otherId].GearScore = 3000;
        test.World.Players[otherId].Channel = 1;
        test.World.Players[otherId].DungeonEnterLimits.Add(new DungeonEnterLimitUpdate {
            DungeonId = RoomId,
            Limit = (int) DungeonEnterLimit.Rookie,
        });

        var partyInfo = new PartyInfo {
            Id = 12,
            LeaderAccountId = session.AccountId,
            LeaderCharacterId = session.CharacterId,
            LeaderName = session.PlayerName,
            CreationTime = 1000,
        };
        partyInfo.Members.Add(new PartyInfo.Types.Member { CharacterId = session.CharacterId, JoinTime = 1000 });
        partyInfo.Members.Add(new PartyInfo.Types.Member { CharacterId = otherId, JoinTime = 2000 });
        Assert.That(session.Party.SetParty(partyInfo), Is.True);

        var inParty = ((short Level, int GearScore)) lowestMember.Invoke(null, [session])!;
        Assert.That(inParty, Is.EqualTo(((short) 60, 3000)));

        // Party 33 (PartySearch for RoomId) must not be blocked by the stale self clone in Party.Members.
        bool matchedRequested = false;
        test.World.PartyWorld = req => {
            if (req.PartyCase == PartyRequest.PartyOneofCase.DungeonMatch) {
                matchedRequested = true;
            }
            return new PartyResponse();
        };
        test.TakeSent();
        var handler = new PartyHandler { World = test.World, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(w => {
            w.WriteByte(33);
            w.WriteInt(RoomId);
        }));

        Assert.That(matchedRequested, Is.True);
        Assert.That(test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.DungeonMatch), Is.Empty);
    }

    // PlayerInfoStorage.ReceiveUpdate on a cold cache entry must not wipe ClubIds or broadcast UpdateField.All
    // when receiving a partial update (e.g. GearScore only).
    [Test]
    public void PlayerInfoStorage_ColdCachePartialUpdate_PreservesClubIdsAndNotifiesPresentFieldsOnly() {
        var test = new TestGameSession();
        long charId = 5001;
        test.World.AddPlayer(4001, charId, "ColdMember");
        test.World.Players[charId].GearScore = 1500;
        test.World.Players[charId].Health = new HealthUpdate { CurrentHp = 800, TotalHp = 1200 };
        test.World.Players[charId].DeathState = (int) DeathState.Metal;
        test.World.Players[charId].UpdateTime = 1_700_000_123;
        test.World.Players[charId].Clubs.Add(new ClubUpdate { Id = 101 });
        test.World.Players[charId].Clubs.Add(new ClubUpdate { Id = 202 });

        var storage = new PlayerInfoStorage(test.World);
        UpdateField? notified = null;
        storage.Listen(charId, new PlayerInfoListener(UpdateField.All, (type, _) => {
            notified = type;
            return false;
        }));

        bool result = storage.ReceiveUpdate(new PlayerUpdateRequest {
            AccountId = 4001,
            CharacterId = charId,
            GearScore = 1500,
        });

        Assert.That(result, Is.True);
        Assert.That(storage.GetOrFetch(charId, out PlayerInfo? cached), Is.True);
        Assert.That(cached!.ClubIds, Is.EqualTo(new long[] { 101, 202 }));
        Assert.That(cached.GearScore, Is.EqualTo(1500));
        Assert.That(cached.CurrentHp, Is.EqualTo(800));
        Assert.That(cached.TotalHp, Is.EqualTo(1200));
        Assert.That(cached.DeathState, Is.EqualTo(DeathState.Metal));
        Assert.That(cached.UpdateTime, Is.EqualTo(1_700_000_123));
        Assert.That(notified, Is.EqualTo(UpdateField.GearScore));
    }

    // On a cold cache miss where GetOrFetch already saw one field (Level) from World while another (GearScore)
    // differs, ReceiveUpdate must still notify all PresentFields on the request so listeners never miss Level.
    [Test]
    public void PlayerInfoStorage_ColdCacheMultiFieldPartialDiff_NotifiesAllPresentFields() {
        var test = new TestGameSession();
        long charId = 5002;
        test.World.AddPlayer(4002, charId, "ColdMulti");
        test.World.Players[charId].Level = 50;
        test.World.Players[charId].GearScore = 1000;

        using var storage = new PlayerInfoStorage(test.World);
        UpdateField? notified = null;
        storage.Listen(charId, new PlayerInfoListener(UpdateField.All, (type, _) => {
            notified = type;
            return false;
        }));

        bool result = storage.ReceiveUpdate(new PlayerUpdateRequest {
            AccountId = 4002,
            CharacterId = charId,
            Level = 50,
            GearScore = 2000,
        });

        Assert.That(result, Is.True);
        Assert.That(storage.GetOrFetch(charId, out PlayerInfo? cached), Is.True);
        Assert.That(cached!.Level, Is.EqualTo(50));
        Assert.That(cached.GearScore, Is.EqualTo(2000));
        Assert.That(notified, Is.EqualTo(UpdateField.Level | UpdateField.GearScore));
    }

    // Activating VIP (ConfigManager.UpdatePremiumTime) updates World and channel PlayerInfo.PremiumTime immediately
    // so BlackMarket fee checks and VIP dungeon limits never see stale 0.
    [Test]
    public void VipActivation_UpdatesWorldAndChannelPlayerInfoImmediately() {
        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        GameSession session = test.Session;
        typeof(ConfigManager).GetField("session", Any)!.SetValue(session.Config, session);

        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        var channels = new ChannelClientLookup();
        using var worldLookup = new PlayerInfoLookup(test.Storage, channels);
        var worldService = new WorldService(null!, null!, channels, worldLookup, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!);

        using var channelStorage = new PlayerInfoStorage(test.World);
        var channelService = new ChannelService(server, channelStorage, test.Storage, null!, null!, null!);
        AddActiveChannel(channels, 1, new ForwardingChannelClient(channelService));

        var worldCache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(worldLookup)!;
        PlayerInfo initial = ((PlayerInfo) session.Player.Value).Clone();
        initial.Channel = 1;
        initial.PremiumTime = 0;
        worldCache[session.CharacterId] = initial;

        typeof(GameSession).GetProperty("PlayerInfo")!.SetValue(session, channelStorage);
        test.World.PlayerInfoWorld = req => worldService.PlayerInfo(req, null!).GetAwaiter().GetResult();
        test.World.PlayerUpdateWorld = req => worldService.UpdatePlayer(req, null!).GetAwaiter().GetResult();
        Assert.That(channelStorage.GetOrFetch(session.CharacterId, out _), Is.True);

        session.Config.UpdatePremiumTime(24);
        Assert.That(channelStorage.Flush(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(worldLookup.Flush(TimeSpan.FromSeconds(2)), Is.True);

        Assert.That(worldLookup.TryGet(session.CharacterId, out PlayerInfo? worldInfo), Is.True);
        Assert.That(worldInfo!.PremiumTime, Is.GreaterThan(0));
        Assert.That(channelStorage.GetOrFetch(session.CharacterId, out PlayerInfo? channelInfo), Is.True);
        Assert.That(channelInfo!.PremiumTime, Is.EqualTo(worldInfo.PremiumTime));
    }

    // ClubManager.SyncUpdate masks UpdateField.Club before checking Map-only, matching GuildManager.SyncUpdate:
    // a combined Map | Health notification sends ClubPacket.UpdateMemberMap (mode 23), not full UpdateMember (mode 24).
    [Test]
    public void ClubSyncUpdate_MapWithHealth_SendsUpdateMemberMap() {
        var test = new TestGameSession();
        test.Start();
        GameSession session = test.Session;

        var info = new PlayerInfo(new CharacterInfo(10, 20, "ClubMate", "", "", Gender.Female, Job.Knight, 50), "", new AchievementInfo(), []) {
            Channel = 1,
            MapId = 2000001,
        };
        var member = new ClubMember { ClubId = 55, Info = info };
        var club = new Club(55, "TestClub", member);
        club.Members[member.CharacterId] = member;

        var manager = (GameClubManager) RuntimeHelpers.GetUninitializedObject(typeof(GameClubManager));
        typeof(GameClubManager).GetField("session", Any)!.SetValue(manager, session);
        typeof(GameClubManager).GetProperty(nameof(GameClubManager.Club))!.SetValue(manager, club);

        test.TakeSent();
        MethodInfo sync = typeof(GameClubManager).GetMethod("SyncUpdate", Any)!;
        PlayerInfo moved = info.Clone();
        moved.MapId = 2000062;
        moved.CurrentHp = 123;
        sync.Invoke(manager, [System.Threading.CancellationToken.None, member.CharacterId, UpdateField.Map | UpdateField.Health, moved]);

        byte[][] clubPackets = test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.Club).ToArray();
        Assert.That(clubPackets, Has.Length.EqualTo(1));
        Assert.That(clubPackets[0][2], Is.EqualTo(23)); // ClubPacket.Command.UpdateMemberMap
    }
}
