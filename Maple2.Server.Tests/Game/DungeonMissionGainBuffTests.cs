using System;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// A GainBuff mission counts the buffs a player gains in a room's field. A saved buff put back when the player enters
// (SetCacheBuffs after a channel move) is no gain, and the lobby counts no mission: the client shows the missions only
// from the room's first field on (RoomStageDungeon mode 0, which the lobby is never sent).
public class DungeonMissionGainBuffTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 90000530;
    private const int BuffId = 10000052;
    private TestGameSession test = null!;
    private DungeonMission mission = null!;
    private FieldPlayer Player => test.Session.Player;

    private void Start(bool lobby) {
        AdditionalEffectMetadata buff = BuffAttributeTests.Effect(BuffId, DisabledBuffTests.Property with { DurationTick = 10_000 });
        test = new TestGameSession();
        test.Start();
        DungeonRoomRecord roomRecord = test.EnterDungeon(TestGameSession.DungeonRoom(Room, 90000531));
        DungeonUserRecord record = test.Session.Dungeon.UserRecord!;
        roomRecord.UserResults[test.CharacterId] = record;
        mission = new DungeonMission(new DungeonMissionMetadata(1, DungeonMissionType.GainBuff, [BuffId], 0, 10, 10, false));
        record.Missions[1] = mission;
        FieldManager field = test.Session.Field!;
        if (lobby) {
            typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(field,
                new InstanceFieldMetadata(field.MapId, InstanceType.DungeonLobby, 0, false, 0, false, 0, 0, 0, 0));
        }
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(buff.Id, buff.Level), buff]);
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, field);
        test.TakeSent();
    }

    [Test]
    public void AGainedBuff_InARoomField_Counts() {
        Start(lobby: false);

        Player.Buffs.AddBuff(Player, Player, BuffId, 1, 1000);

        Assert.That((int) mission.Counter, Is.EqualTo(1));
    }

    [Test]
    public void ARestoredBuff_DoesNotCount() {
        Start(lobby: false);

        Player.Buffs.AddBuff(Player, Player, BuffId, 1, 1000, durationMs: 5000, restored: true);

        Assert.That((int) mission.Counter, Is.Zero);
    }

    [Test]
    public void ABuffGainedInTheLobby_DoesNotCount() {
        Start(lobby: true);

        Player.Buffs.AddBuff(Player, Player, BuffId, 1, 1000);

        Assert.That((int) mission.Counter, Is.Zero);
    }
}
