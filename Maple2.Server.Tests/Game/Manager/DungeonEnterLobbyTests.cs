using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using Maple2.Database.Extensions;

namespace Maple2.Server.Tests.Game.Manager;

// The party panel's Enter Dungeon (DungeonManager.EnterLobby): the world is asked whether the room still stands before
// the move. A room that is gone clears the party's dungeon only when the party still names that room; a member holding
// an older room id takes over the party's current room instead. The room and the party are made up.
public class DungeonEnterLobbyTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 23050501;
    private const int PartyRoomId = 55;
    private const int Union = 23050502;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private readonly List<PartyRequest> partyAsked = [];

    private void Start(MigrationError check = MigrationError.ok, bool limitEnter = false, bool union = false) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 50000016) with { LimitEnter = limitEnter };
        if (union) {
            room = room with { Reward = room.Reward with { UnionRewardId = Union } };
        }
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> {
            [Room] = room,
            [Union] = TestGameSession.DungeonRoom(Union, 50000016) with { LimitEnter = limitEnter },
        }));
        test.Start();
        session.Party = new PartyManager(test.World, session);
        test.World.PartyWorld = request => {
            partyAsked.Add(request);
            return new PartyResponse();
        };
        test.World.FieldWorld = _ => new FieldResponse { Error = (int) check };
        test.TakeSent();
    }

    private Party Join() {
        var member = new PartyMember {
            PartyId = 5,
            Info = new PlayerInfo(new CharacterInfo(session.AccountId, session.CharacterId, "member", "", "", Gender.Male, Job.Newbie, 20),
                "", new AchievementInfo(), []) { Channel = 1 },
        };
        var party = new Party(5, member) { DungeonId = Room, DungeonLobbyRoomId = PartyRoomId, DungeonSet = true };
        party.Members[member.CharacterId] = member;
        typeof(PartyManager).GetField("<Party>k__BackingField", Any)!.SetValue(session.Party, party);
        return party;
    }

    private void HoldRoom(int roomId) =>
        typeof(DungeonManager).GetProperty("LobbyRoomId", Any)!.SetValue(session.Dungeon, roomId);

    private SendOp[] Ops() => test.TakeSent().Select(TestGameSession.Op).ToArray();

    // A limitEnter room without a count left is not entered from the party panel: the cooldown error, no move.
    [Test]
    public void ALimitEnterRoomWithNoCountLeft_TheCooldownError() {
        Start();
        Join();
        DungeonRoomMetadata room = test.TableMetadata.DungeonRoomTable.Entries[Room];
        room = room with { LimitEnter = true, Reward = room.Reward with { Count = 1 } };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        session.Dungeon.Metadata = room;
        session.Dungeon.Records[Room].UnionClears = 1;
        session.Dungeon.Records[Room].UnionCooldownTimestamp = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        bool checkedRoom = false;
        test.World.FieldWorld = _ => {
            checkedRoom = true;
            return new FieldResponse();
        };

        session.Dungeon.EnterLobby();

        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.RoomDungeon }));
        Assert.That(checkedRoom, Is.False);
    }

    // The same room asked for through World (a party match or the party's Enter Dungeon on another channel): the
    // channel holding the requester's session refuses to make it when no count is left.
    [Test]
    public void CreateDungeon_ALimitEnterRoomWithNoCountLeft_IsRefused() {
        Start();
        DungeonRoomMetadata room = test.TableMetadata.DungeonRoomTable.Entries[Room];
        room = room with { LimitEnter = true, Reward = room.Reward with { Count = 1 } };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        session.Dungeon.Records[Room].UnionClears = 1;
        session.Dungeon.Records[Room].UnionCooldownTimestamp = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session });
        var channel = new ChannelService(server, null!, test.Storage, test.ServerTableMetadata, test.TableMetadata, test.ItemMetadata);

        FieldResponse response = channel.Field(new FieldRequest {
            RequesterId = session.CharacterId,
            CreateDungeon = new FieldRequest.Types.CreateDungeon { DungeonId = Room, Size = 1, PartyId = 5, RandomMatch = true },
        }, null!).GetAwaiter().GetResult();

        Assert.That((MigrationError) response.Error, Is.EqualTo(MigrationError.s_move_err_FailCreateDungeon));
    }

    [Test]
    public void WithoutAParty_TheNotFoundPartyError() {
        Start();
        session.Dungeon.EnterLobby();
        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.GameToGame }));
    }

    [Test]
    public void AnotherCheckError_IsSentAndTheDungeonIsKept() {
        Start(MigrationError.s_move_err_no_server);
        Join();
        session.Dungeon.EnterLobby();
        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.GameToGame }));
        Assert.That(partyAsked, Is.Empty);
    }

    [Test]
    public void ARoomGoneThatThePartyNoLongerNames_TakesOverThePartysRoom() {
        Start(MigrationError.s_move_err_dungeon_not_exist_2);
        Join();
        HoldRoom(99);

        session.Dungeon.EnterLobby();

        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.GameToGame }));
        Assert.That(partyAsked, Is.Empty);
        Assert.That(session.Dungeon.Metadata?.Id, Is.EqualTo(Room));
    }

    [Test]
    public void ARoomGoneThatThePartyStillNames_ClearsThePartysDungeon() {
        Start(MigrationError.s_move_err_dungeon_not_exist_2);
        Join();
        HoldRoom(PartyRoomId);

        session.Dungeon.EnterLobby();

        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.GameToGame }));
        PartyRequest cleared = partyAsked.Single();
        Assert.That((cleared.SetDungeon.PartyId, cleared.SetDungeon.DungeonId, cleared.SetDungeon.Set), Is.EqualTo((5, 0, false)));
        Assert.That(session.Dungeon.Metadata, Is.Null);
    }

    // A member who joined the party after the room was made enters by its own request; it is held to what creating
    // the room asks: its enter limits and a limitEnter room's count left.
    private void JoinTheRoom() {
        Join();
        session.Dungeon.SetDungeon(Room, PartyRoomId, true);
    }

    [Test]
    public void AMemberBelowTheRoomsLevel_IsRefusedBeforeTheMove() {
        Start();
        JoinTheRoom();
        session.Player.Value.Character.DungeonEnterLimits[Room] = DungeonEnterLimit.MinLevel;

        session.Dungeon.EnterLobby();

        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.FieldEntrance }));
        Assert.That(test.World.Moves, Is.Empty);
    }

    [Test]
    public void AVeteranMember_Enters() {
        Start();
        JoinTheRoom();
        session.Player.Value.Character.DungeonEnterLimits[Room] = DungeonEnterLimit.Veteran;

        session.Dungeon.EnterLobby();

        Assert.That(test.World.Moves.Single().RoomId, Is.EqualTo(PartyRoomId));
    }

    [TestCase((byte) 10, false)]
    [TestCase((byte) 9, true)]
    public void ALimitEnterRoom_IsEnteredWhileTheMemberHasACountLeft(byte clears, bool enters) {
        Start(limitEnter: true);
        JoinTheRoom();
        session.Dungeon.Records[Room] = new DungeonRecord(Room) { UnionClears = clears, UnionCooldownTimestamp = DateTime.Now.ToEpochSeconds() + 3600 };

        session.Dungeon.EnterLobby();

        Assert.That(test.World.Moves.Count, Is.EqualTo(enters ? 1 : 0));
        if (!enters) {
            Assert.That(Ops(), Is.EqualTo(new[] { SendOp.RoomDungeon }));
        }
    }

    // A union room's count is on the union's record: the cooldown error names the union, whose record the client
    // shows (dungeonrecordcli.cpp:338-349); the entered room has no record of its own.
    [Test]
    public void AUnionRoomWithNoCountLeft_TheCooldownErrorNamesTheUnion() {
        Start(limitEnter: true, union: true);
        JoinTheRoom();
        session.Dungeon.Records[Union] = new DungeonRecord(Union) { UnionClears = 10, UnionCooldownTimestamp = DateTime.Now.ToEpochSeconds() + 3600 };

        session.Dungeon.EnterLobby();

        Assert.That(test.World.Moves, Is.Empty);
        byte[] error = test.TakeSent().Single();
        Assert.That(TestGameSession.Op(error), Is.EqualTo(SendOp.RoomDungeon));
        Assert.That(BitConverter.ToInt32(error, 2 + 1), Is.EqualTo(4));
        Assert.That(BitConverter.ToInt32(error, 2 + 1 + 4), Is.EqualTo(Union));
    }
}
