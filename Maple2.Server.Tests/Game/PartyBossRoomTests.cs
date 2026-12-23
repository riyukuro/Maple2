using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game;

// A leader neither invites nor kicks while a boss of the party's dungeon room is fought: the client sends both at any
// time and has a refusal for each (s_party_invite_boss_room, s_party_expel_boss_room).
public class PartyBossRoomTests : NpcCastFixture {
    private const int Room = 90000510;
    private const long MemberId = 987654;
    private readonly List<PartyRequest.PartyOneofCase> asked = [];
    private bool inRoom;
    private PartyHandler handler = null!;

    protected override void OnStarted() {
        if (!inRoom) {
            return;
        }
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000511) with { GroupType = DungeonGroupType.normal };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.EnterDungeon(room);
        typeof(DungeonFieldManager).GetField(nameof(DungeonFieldManager.RoomFields), Any)!
            .SetValue(Field, new ConcurrentDictionary<int, DungeonFieldManager>());
        SetTriggers();
    }

    // The player leads a party of two in the npc's field; the npc has the player as its target.
    private void StartWith(int npcClass, bool room = true) {
        inRoom = room;
        NpcMetadata metadata = AiStateTests.Npc(CasterId);
        CasterMetadata = metadata with { Basic = metadata.Basic with { Class = npcClass, Friendly = 0 } };
        StartCaster(["Idle_A", "Attack_Idle_A", "Dead_A"]);
        // The field's tick is the machine's, as on a running server (FieldManager.Update); the fixture sets a fixed one.
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Environment.TickCount64);
        LastExchange(0);

        asked.Clear();
        test.World.PartyWorld = request => {
            asked.Add(request.PartyCase);
            return new PartyResponse();
        };
        test.Session.Party = new PartyManager(test.World, test.Session);
        PartyMember Member(long characterId) => new() {
            PartyId = 5,
            Info = new PlayerInfo(new CharacterInfo(characterId + 1000, characterId, "member" + characterId, "", "", Gender.Male, Job.Newbie, 20),
                "", new AchievementInfo(), []) { Channel = 1 },
        };
        var party = new Party(5, Member(test.CharacterId));
        party.Members[test.CharacterId] = Member(test.CharacterId);
        party.Members[MemberId] = Member(MemberId);
        typeof(PartyManager).GetField("<Party>k__BackingField", Any)!.SetValue(test.Session.Party, party);
        handler = new PartyHandler { World = test.World, ServerTableMetadata = test.ServerTableMetadata };
        test.TakeSent();
    }

    private void SetTarget(IActor? target) => typeof(BattleState).GetProperty(nameof(BattleState.Target))!.SetValue(npc.BattleState, target);

    private PartyError[] Errors() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.Party && packet[2] == 0)
        .Select(packet => (PartyError) packet[3]).ToArray();

    private PartyError[] Kick() {
        handler.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteLong(MemberId);
        }));
        return Errors();
    }

    // A name nobody has: the boss is looked at before the name.
    private PartyError[] Invite() {
        handler.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteUnicodeString("nobody");
        }));
        return Errors();
    }

    private void AssertRefused() {
        Assert.That(Kick(), Is.EqualTo(new[] { PartyError.s_party_expel_boss_room }));
        Assert.That(Invite(), Is.EqualTo(new[] { PartyError.s_party_invite_boss_room }));
        Assert.That(asked, Is.Empty);
    }

    private void AssertAllowed() {
        Assert.That(Kick(), Is.Empty);
        Assert.That(asked, Is.EqualTo(new[] { PartyRequest.PartyOneofCase.Kick }));
        Assert.That(Invite(), Is.EqualTo(new[] { PartyError.s_party_err_cannot_invite }));
    }

    [Test]
    public void AFoughtBoss_Refuses() {
        StartWith(npcClass: 3);

        AssertRefused();
    }

    // A hurt boss between two targets is still fought.
    [Test]
    public void AHurtBossWithNoTargetInBattle_Refuses() {
        StartWith(npcClass: 3);
        SetTarget(null);
        npc.BattleState.KeepBattle = true;
        AssertAllowed();

        asked.Clear();
        npc.Stats.Values[BasicAttribute.Health].Add(-1);

        AssertRefused();
    }

    [Test]
    public void ABossNobodyFights_Allows() {
        StartWith(npcClass: 3);
        SetTarget(null);

        AssertAllowed();
    }

    [Test]
    public void ADeadBoss_Allows() {
        StartWith(npcClass: 3);
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.IsDead))!.SetValue(npc, true);

        AssertAllowed();
    }

    [Test]
    public void AnotherMonster_Allows() {
        StartWith(npcClass: 1);

        AssertAllowed();
    }

    // A boss outside a dungeon room (a field boss): the texts speak of a dungeon boss.
    [Test]
    public void ABossOutsideADungeon_Allows() {
        StartWith(npcClass: 3, room: false);

        AssertAllowed();
    }

    // The owner's own test room is not a dungeon run.
    [Test]
    public void ADesignLabRoom_Allows() {
        StartWith(npcClass: 3);
        Field.SetDesignLabOwner(test.CharacterId);

        AssertAllowed();
    }

    // The boss stands in another field of the room than the leader.
    [Test]
    public void ABossInAnotherFieldOfTheRoom_Refuses() {
        StartWith(npcClass: 3);
        DungeonFieldManager stage = test.AddRoomField(90000512);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(stage, Field.Mobs);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Players>k__BackingField", Any)!.SetValue(stage, Field.Players);

        AssertRefused();

        // The players left that field: it runs no more, and its boss keeps the target it had.
        asked.Clear();
        typeof(FieldManager).GetField("<Players>k__BackingField", Any)!.SetValue(stage, new ConcurrentDictionary<int, FieldPlayer>());

        AssertAllowed();
    }

    private void LastExchange(int msAgo) =>
        typeof(BattleState).GetField("engagedTick", Any)!.SetValue(npc.BattleState, Environment.TickCount64 - msAgo);

    // A boss with a target it cannot reach or hit, and no one hits it: the party is held for the fight time only.
    [Test]
    public void ABossThatHangs_HoldsThePartyForTheFightTimeOnly() {
        StartWith(npcClass: 3);
        LastExchange(DungeonFieldManager.BossFightMs - 5000);
        AssertRefused();

        LastExchange(DungeonFieldManager.BossFightMs + 1000);
        AssertAllowed();
        asked.Clear();

        // The next hit makes it a fight again.
        npc.BattleState.Hit();
        AssertRefused();
    }

    // A hurt boss that stays in battle until its death (keep_battle), with nobody fighting it any more.
    [Test]
    public void AHurtBossThatNeverLeavesBattle_HoldsThePartyForTheFightTimeOnly() {
        StartWith(npcClass: 3);
        SetTarget(null);
        npc.BattleState.KeepBattle = true;
        npc.Stats.Values[BasicAttribute.Health].Add(-1);
        LastExchange(DungeonFieldManager.BossFightMs + 1000);

        AssertAllowed();
    }

    // Everyone on the boss's field is dead.
    [Test]
    public void ABossOverADeadParty_Allows() {
        StartWith(npcClass: 3);
        typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, true);

        AssertAllowed();
    }

    // The boss walked home and is hurt still, or was taken off the field.
    [TestCase(true)]
    [TestCase(false)]
    public void ABossThatWasResetOrIsGone_Allows(bool reset) {
        StartWith(npcClass: 3);
        if (reset) {
            npc.Stats.Values[BasicAttribute.Health].Add(-1);
            SetTarget(null);
        } else {
            Field.Mobs.TryRemove(npc.ObjectId, out _);
        }

        AssertAllowed();
    }
}
