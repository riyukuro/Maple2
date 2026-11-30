using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// The closing photo's records come from the combat path of a dungeon room's field: the damage a player deals to an
// npc (FieldNpc.CreditDamage), the hits it lands and takes (Actor.ApplyDamage) and the bosses it gives the killing
// blow (FieldNpc.OnDeath). In a field that is not a dungeon room nothing is counted.
public class DungeonPhotoCombatTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Dead_A"];
    private const int Room = 90000510;
    private bool inRoom;
    private DungeonUserRecord record = null!;

    protected override void OnStarted() {
        if (!inRoom) {
            return;
        }
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000511) with { GroupType = DungeonGroupType.normal };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        DungeonRoomRecord roomRecord = test.EnterDungeon(room);
        record = test.Session.Dungeon.UserRecord!;
        roomRecord.UserResults[test.CharacterId] = record;
        SetTriggers();
    }

    private void StartIn(bool room, int npcClass = 1) {
        inRoom = room;
        NpcMetadata metadata = AiStateTests.Npc(CasterId);
        CasterMetadata = metadata with { Basic = metadata.Basic with { Class = npcClass, Friendly = 0 } };
        StartCaster(Rig);
        if (!room) {
            // A record of an earlier room, kept by the session.
            record = new DungeonUserRecord(Room, test.CharacterId);
            test.Session.Dungeon.UserRecord = record;
        }
    }

    // A constant attack of hits of the given value (no critical roll).
    private static (DamageRecord Damage, SkillMetadataAttack Attack) ConstAttack(int hits, long value) {
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(1, 1, null, property, null!, null!);
        SkillMetadataAttack attack = Attack("p0") with {
            Damage = new SkillMetadataDamage(Count: hits, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: value,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        return (new DamageRecord(skill, attack), attack);
    }

    private void PlayerHits(int hits, long value) {
        (DamageRecord damage, SkillMetadataAttack attack) = ConstAttack(hits, value);
        npc.ApplyDamage(test.Session.Player, damage, attack);
    }

    [Test]
    public void PlayerHitsOnAnNpc_AddTheDamageAndTheHits() {
        StartIn(room: true);

        PlayerHits(2, 30);
        PlayerHits(3, 10);

        Assert.That((record.Accumulation(DungeonAccumulationRecordType.TotalDamage), record.Accumulation(DungeonAccumulationRecordType.TotalHitCount)),
            Is.EqualTo((90L, 5L)));
    }

    [Test]
    public void NpcHitsOnThePlayer_CountAsHitsTaken() {
        StartIn(room: true);
        // The player's hit state, which the test player is made without.
        FieldPlayer player = test.Session.Player;
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, new RegenClock());
        (DamageRecord damage, SkillMetadataAttack attack) = ConstAttack(2, 1);

        test.Session.Player.ApplyDamage(npc, damage, attack);

        Assert.That(record.Accumulation(DungeonAccumulationRecordType.HitsTaken), Is.EqualTo(2));
    }

    // A boss (class 3 and up, hostile; Npc.IsBoss) killed by the player counts one final blow; another npc none.
    [TestCase(3, 1)]
    [TestCase(1, 0)]
    public void KillingBlow_OnABoss_CountsOne(int npcClass, long blows) {
        StartIn(room: true, npcClass);

        PlayerHits(1, 1_000_000);
        npc.Update(System.Environment.TickCount64);

        Assert.That(npc.IsDead, Is.True);
        Assert.That(record.Accumulation(DungeonAccumulationRecordType.BossFinalBlows), Is.EqualTo(blows));
    }

    [Test]
    public void OutsideADungeonRoom_NothingCounts() {
        StartIn(room: false, npcClass: 3);

        PlayerHits(1, 1_000_000);
        npc.Update(System.Environment.TickCount64);

        Assert.That(DungeonPhotoRulesTotal(), Is.Zero);
    }

    private long DungeonPhotoRulesTotal() {
        long total = 0;
        foreach (DungeonAccumulationRecordType type in Maple2.Model.Validators.DungeonPhotoRules.PhotoTypes) {
            total += record.Accumulation(type);
        }
        return total;
    }
}

// The closing photo's healing record: the health a player's heal restored in a dungeon room's field (Buff.ApplyRecovery),
// not the part past full health, and nothing for a heal another actor cast.
public class DungeonPhotoHealTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Room = 90000520;
    private const int HealId = 10000051;
    private TestGameSession test = null!;
    private DungeonUserRecord record = null!;
    private FieldPlayer Player => test.Session.Player;

    private void Start() {
        var recovery = new AdditionalEffectMetadataRecovery(RecoveryRate: 0, HpValue: 300, HpRate: 0, HpConsumeRate: 0,
            SpValue: 0, SpRate: 0, SpConsumeRate: 0, EpValue: 0, EpRate: 0, DisableCrit: true);
        AdditionalEffectMetadata heal = BuffAttributeTests.Effect(HealId, DisabledBuffTests.Property with { DurationTick = 100, IntervalTick = 100 })
            with { Recovery = recovery, Dot = new AdditionalEffectMetadataDot(null, null) };
        test = new TestGameSession();
        test.Start();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 90000521) with { GroupType = DungeonGroupType.normal };
        test.EnterDungeon(room);
        record = test.Session.Dungeon.UserRecord!;
        FieldManager field = test.Session.Field!;
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(heal.Id, heal.Level), heal]);
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, field);
        test.TakeSent();
    }

    [TestCase(true, 9_900, 100)]
    [TestCase(true, 5_000, 300)]
    [TestCase(false, 5_000, 0)]
    public void Heal_AddsTheRestoredHealthOfAPlayersHeal(bool byPlayer, long health, long counted) {
        Start();
        Stat stat = Player.Stats.Values[BasicAttribute.Health];
        (stat.Total, stat.Current) = (10_000, health);

        Player.Buffs.AddBuff(byPlayer ? Player : test.Session.Field!.FieldActor, Player, HealId, 1, 1000);
        Player.Buffs.Update(1000);

        Assert.That(stat.Current, Is.EqualTo(health + 300).Or.EqualTo(10_000));
        Assert.That(record.Accumulation(DungeonAccumulationRecordType.TotalHealing), Is.EqualTo(counted));
    }
}
