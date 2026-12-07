using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The tombstone of a dead player: the break by other players revives in place (the client's break only hides the tomb,
// PC::FUN_14165d300, pc.cpp:3464-3507), and the dark tombstone (a death inside the death penalty) takes no hit of
// another player, as it takes none of the pet.
public class TombstoneRevivalTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Map = 2000001;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(Map));
        // Five hits for a first death (constants hitPerDeadCount).
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { hitPerDeadCount = 5, maxDeadCount = 1 });
        FieldManager field = session.Field!;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(session.Player, field);
        typeof(ConfigManager).GetField("session", Any)!.SetValue(session.Config, session);
        session.Party = new PartyManager(test.World, session);
        session.Ride = new RideManager(session);
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(session.Player, new HealthSyncClock());
        StubSkillTree();
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetTable(new CharacterAbilityTable(new Dictionary<int, CharacterAbilityTable.Entry>()));
        test.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        typeof(GuildManager).GetField("session", Any)!.SetValue(session.Guild, session);
        var spawns = new ConcurrentDictionary<int, FieldPlayerSpawnPoint>();
        typeof(FieldManager).GetField("fieldPlayerSpawnPoints", Any)!.SetValue(field, spawns);
        spawns[1] = new FieldPlayerSpawnPoint(field, 9001, new SpawnPointPC(1, new Vector3(300, 0, 0), Vector3.Zero, true, true), 1);
        session.Player.Position = new Vector3(40, 50, 60);
        typeof(FieldPlayer).GetProperty(nameof(FieldPlayer.IsDead))!.SetValue(session.Player, true);
        session.Player.Tombstone = new Tombstone(session.Player, 0);
    }

    // A revive gives the lasting buffs back: an empty skill tree, so no passive is asked for.
    private void StubSkillTree() {
        var info = (SkillInfo) RuntimeHelpers.GetUninitializedObject(typeof(SkillInfo));
        IDictionary<int, SkillInfo.Skill>[,] Empty() {
            var tree = new IDictionary<int, SkillInfo.Skill>[SkillInfo.SKILL_TYPES, SkillInfo.SKILL_RANKS];
            for (int type = 0; type < SkillInfo.SKILL_TYPES; type++) {
                for (int rank = 0; rank < SkillInfo.SKILL_RANKS; rank++) {
                    tree[type, rank] = new Dictionary<int, SkillInfo.Skill>();
                }
            }
            return tree;
        }
        typeof(SkillInfo).GetField("Skills", Any)!.SetValue(info, Empty());
        typeof(SkillInfo).GetField("SubSkills", Any)!.SetValue(info, Empty());
        var skill = (SkillManager) RuntimeHelpers.GetUninitializedObject(typeof(SkillManager));
        typeof(SkillManager).GetField("session", Any)!.SetValue(skill, session);
        typeof(SkillManager).GetField("passiveBuffs", Any)!.SetValue(skill, new Dictionary<int, short>());
        typeof(SkillManager).GetField(nameof(SkillManager.SkillInfo), Any)!.SetValue(skill, info);
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), Any)!.SetValue(session.Config, skill);
    }

    private void BreakTombstone() {
        Tombstone tombstone = session.Player.Tombstone!;
        while (tombstone.HitsRemaining > 0) {
            tombstone.Hit();
        }
    }

    [Test]
    public void BrokenTombstone_RevivesWhereThePlayerFell() {
        test.TakeSent();
        BreakTombstone();

        session.Player.UpdateDeath(session.Field!.FieldTick + 1);

        Assert.Multiple(() => {
            Assert.That(session.Player.IsDead, Is.False);
            Assert.That(session.Player.Position, Is.EqualTo(new Vector3(40, 50, 60)));
            Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.UserMoveByPortal));
        });
    }

    // A map with doNotRevivalHere closes the revives in place: there the break is the safe revive, to the spawn point.
    [Test]
    public void BrokenTombstone_OnAMapWithoutRevivalHere_GoesToTheSpawn() {
        FieldManager field = session.Field!;
        MapMetadata map = field.Metadata with { Property = field.Metadata.Property with { NoRevivalHere = true } };
        typeof(FieldManager).GetField(nameof(FieldManager.Metadata))!.SetValue(field, map);
        test.TakeSent();
        BreakTombstone();

        session.Player.UpdateDeath(field.FieldTick + 1);

        Assert.Multiple(() => {
            Assert.That(session.Player.IsDead, Is.False);
            Assert.That(session.Player.Position, Is.EqualTo(new Vector3(300, 0, 25)));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.UserMoveByPortal));
        });
    }

    [Test]
    public void SafeRevive_StillGoesToTheSpawn() {
        Assert.That(session.Player.Revive(), Is.True);
        Assert.That(session.Player.Position, Is.EqualTo(new Vector3(300, 0, 25)));
    }

    // The enabled spawn point keeps the same-map revive even when a safe zone is nearer to the death spot (the Zakum
    // altar's zone is on the arena floor, its spawn the entry ledge), or no nearer.
    [TestCase(100f, 50f)]
    [TestCase(900f, 0f)]
    public void SafeRevive_KeepsTheEnabledSpawn_OverAnySafeZone(float x, float y) {
        UseSafeZones(new Ms2SafeZone(new Vector3(x, y, 0), Vector3.Zero, true));

        Assert.That(session.Player.Revive(), Is.True);

        Assert.That(session.Player.Position, Is.EqualTo(new Vector3(300, 0, 25)));
    }

    // A map with safe zones and no enabled spawn point revives at the nearest zone on the navigation mesh.
    [Test]
    public void SafeRevive_WithoutAnEnabledSpawn_GoesToTheNearestSafeZone() {
        DisableSpawns();
        UseSafeZones(new Ms2SafeZone(new Vector3(100, 50, 0), new Vector3(0, 0, 90), true),
            new Ms2SafeZone(new Vector3(300, 300, 0), Vector3.Zero, true));
        test.TakeSent();

        Assert.That(session.Player.Revive(), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Player.Position, Is.EqualTo(new Vector3(100, 50, 25)));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.UserMoveByPortal));
        });
    }

    // Without an enabled spawn and with no zone on the navigation mesh the player is not moved, as before.
    [Test]
    public void SafeRevive_WithoutAnEnabledSpawnOrUsableZone_StaysPut() {
        DisableSpawns();
        UseSafeZones(new Ms2SafeZone(new Vector3(100, 5000, 0), Vector3.Zero, true));
        // The test player is built without its constructor; the revive logs the missing spawn.
        typeof(Actor<Player>).GetField("Logger", Any)!.SetValue(session.Player, Serilog.Log.ForContext<Player>());

        Assert.That(session.Player.Revive(), Is.True);

        Assert.That(session.Player.Position, Is.EqualTo(new Vector3(40, 50, 60)));
    }

    private void DisableSpawns() {
        var spawns = (ConcurrentDictionary<int, FieldPlayerSpawnPoint>) typeof(FieldManager).GetField("fieldPlayerSpawnPoints", Any)!.GetValue(session.Field)!;
        foreach (FieldPlayerSpawnPoint spawn in spawns.Values) {
            spawn.Enable = false;
        }
    }

    // The field's navigation (one flat poly) and the map's safe zones.
    private void UseSafeZones(params Ms2SafeZone[] zones) {
        FieldManager field = session.Field!;
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(field, TriggerHallGameTests.FlatNavigation());
        var entities = (MapEntityMetadata) RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<SafeZones>k__BackingField", Any)!.SetValue(entities, zones);
        typeof(FieldManager).GetField("<Entities>k__BackingField", Any)!.SetValue(field, entities);
    }

    [TestCase(DeathState.Metal, 3, false)]
    [TestCase(DeathState.FirstDeath, 3, true)]
    [TestCase(DeathState.FirstDeath, 0, false)]
    [TestCase(DeathState.Metal, 0, false)]
    public void AnotherPlayersHit_TakesNoDarkTombstone(DeathState state, int hitsLeft, bool hits) {
        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, 2);
        session.Field!.Players[2] = other.Session.Player;
        other.Session.Field = session.Field;
        session.Player.DeathState = state;
        Tombstone tombstone = session.Player.Tombstone!;
        while (tombstone.HitsRemaining > hitsLeft) {
            tombstone.Hit();
        }
        int before = tombstone.HitsRemaining;
        Assume.That(before, Is.EqualTo(hitsLeft));

        new TombstoneHandler().Handle(other.Session, TestGameSession.Packet(writer => {
            writer.WriteInt(session.Player.ObjectId);
            writer.WriteInt(1);
        }));

        Assert.That(tombstone.HitsRemaining, hits ? Is.EqualTo(before - 1) : Is.EqualTo(before));
    }

    // Another player (object id 2) on the field, standing at the tombstone.
    private GameSession Hitter() {
        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, 2);
        session.Field!.Players[2] = other.Session.Player;
        other.Session.Field = session.Field;
        other.Session.Player.Position = session.Player.Position;
        session.Player.DeathState = DeathState.FirstDeath;
        return other.Session;
    }

    private void Hit(GameSession hitter) {
        new TombstoneHandler().Handle(hitter, TestGameSession.Packet(writer => {
            writer.WriteInt(session.Player.ObjectId);
            writer.WriteInt(1);
        }));
    }

    // The client's hit is its own skill meeting the tombstone (worldservice_1.cpp:9330-9376): a dead player casts no
    // skill, and one across the map reaches no tombstone. Before, both hits counted.
    [Test]
    public void AnotherPlayersHit_FromADeadPlayer_IsRefused() {
        GameSession hitter = Hitter();
        typeof(FieldPlayer).GetField("isDead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hitter.Player, true);
        byte before = session.Player.Tombstone!.HitsRemaining;

        Hit(hitter);

        Assert.That(session.Player.Tombstone!.HitsRemaining, Is.EqualTo(before));
    }

    [TestCase(1000f, true)]
    [TestCase(3000f, false)]
    public void AnotherPlayersHit_OnlyFromNear(float away, bool hits) {
        GameSession hitter = Hitter();
        hitter.Player.Position = session.Player.Position + new Vector3(away, 0, 0);
        byte before = session.Player.Tombstone!.HitsRemaining;

        Hit(hitter);

        Assert.That(session.Player.Tombstone!.HitsRemaining, Is.EqualTo(hits ? before - 1 : before));
    }

    // A burst of hit packets counts only a skill run's worth (TombstoneRules.HitsPerWindow) in a window. Before, each
    // counted, so one burst broke any tombstone.
    [Test]
    public void AnotherPlayersHits_InABurst_CountUpToTheWindow() {
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { hitPerDeadCount = 30, maxDeadCount = 1 });
        session.Player.Tombstone = new Tombstone(session.Player, 0);
        GameSession hitter = Hitter();
        byte before = session.Player.Tombstone.HitsRemaining;
        Assume.That((int) before, Is.GreaterThan(TombstoneRules.HitsPerWindow + 5));

        for (int i = 0; i < TombstoneRules.HitsPerWindow + 5; i++) {
            Hit(hitter);
        }

        Assert.That(session.Player.Tombstone.HitsRemaining, Is.EqualTo(before - TombstoneRules.HitsPerWindow));
    }

    // One area skill meets several tombstones and the client sends a hit for each (worldservice_1.cpp:9322-9377): the
    // pace is per tombstone, so hits on a second tombstone count in full. Before, one hitter's budget was shared by all.
    [Test]
    public void AnotherPlayersAreaHits_OnTwoTombstones_CountOnEach() {
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { hitPerDeadCount = 30, maxDeadCount = 1 });
        session.Player.Tombstone = new Tombstone(session.Player, 0);
        GameSession hitter = Hitter();
        var second = new TestGameSession(test.Options);
        second.Start();
        second.SetServerTable(second.ServerTableMetadata.ConstantsTable with { hitPerDeadCount = 30, maxDeadCount = 1 });
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(second.Session.Player, 3);
        session.Field!.Players[3] = second.Session.Player;
        second.Session.Field = session.Field;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(second.Session.Player, session.Field);
        second.Session.Player.Position = session.Player.Position;
        second.Session.Player.DeathState = DeathState.FirstDeath;
        second.Session.Player.Tombstone = new Tombstone(second.Session.Player, 0);
        byte firstBefore = session.Player.Tombstone.HitsRemaining;
        byte secondBefore = second.Session.Player.Tombstone.HitsRemaining;
        Assume.That((int) secondBefore, Is.GreaterThan(TombstoneRules.HitsPerWindow));

        for (int i = 0; i < TombstoneRules.HitsPerWindow; i++) {
            Hit(hitter);
        }
        for (int i = 0; i < TombstoneRules.HitsPerWindow; i++) {
            new TombstoneHandler().Handle(hitter, TestGameSession.Packet(writer => {
                writer.WriteInt(3);
                writer.WriteInt(1);
            }));
        }

        Assert.That(session.Player.Tombstone.HitsRemaining, Is.EqualTo(firstBefore - TombstoneRules.HitsPerWindow));
        Assert.That(second.Session.Player.Tombstone.HitsRemaining, Is.EqualTo(secondBefore - TombstoneRules.HitsPerWindow));
    }

    // A disableRevivalHere buff on the owner blocks revival as the dark tombstone does (PC::IsRevivalBlocked, pc.cpp:2009):
    // the client shows no tombstone bar, and a break would revive in place where that buff refuses it.
    [Test]
    public void AnotherPlayersHit_TakesNoTombstoneWhileABuffBlocksRevival() {
        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, 2);
        session.Field!.Players[2] = other.Session.Player;
        other.Session.Field = session.Field;
        session.Player.DeathState = DeathState.FirstDeath;
        AdditionalEffectMetadata noRevive = DisabledBuffTests.Effect(50005500, property: DisabledBuffTests.Property with { DisableRevivalHere = true });
        var held = (System.Collections.Concurrent.ConcurrentDictionary<int, List<Buff>>) typeof(BuffManager).GetField("buffs", Any)!.GetValue(session.Player.Buffs)!;
        held[50005500] = [DisabledBuffTests.Held(noRevive, true)];
        byte before = session.Player.Tombstone!.HitsRemaining;

        new TombstoneHandler().Handle(other.Session, TestGameSession.Packet(writer => {
            writer.WriteInt(session.Player.ObjectId);
            writer.WriteInt(1);
        }));

        Assert.That(session.Player.Tombstone!.HitsRemaining, Is.EqualTo(before));
    }

    // The owner's pet: its Revival 3 revives the owner at once (GMS2: the owner's Revival packet, then the Tombstone
    // packet with no hits left, no hitter and the pet flag), whatever hits the tombstone had left.
    private FieldPet MakePet(long enteredTick) {
        var pet = (FieldPet) RuntimeHelpers.GetUninitializedObject(typeof(FieldPet));
        typeof(FieldPet).GetField("owner", Any)!.SetValue(pet, session.Player);
        typeof(Actor<Npc>).GetField("<Field>k__BackingField", Any)!.SetValue(pet, session.Field);
        typeof(FieldPet).GetField("reviveEnterTick", Any)!.SetValue(pet, enteredTick);
        var movement = (Maple2.Server.Game.Model.ActorStateComponent.MovementState) RuntimeHelpers.GetUninitializedObject(typeof(Maple2.Server.Game.Model.ActorStateComponent.MovementState));
        typeof(Maple2.Server.Game.Model.ActorStateComponent.MovementState).GetProperty("State")!.SetValue(movement, ActorState.SummonRevive);
        typeof(FieldNpc).GetField("MovementState", Any)!.SetValue(pet, movement);
        // Make the pet's buffs readable: an empty manager.
        typeof(Actor<Npc>).GetField("<Buffs>k__BackingField", Any)!.SetValue(pet, session.Player.Buffs);
        return pet;
    }

    [Test]
    public void PetRevive_RevivesTheOwnerAtOnceAndSendsThePetFlag() {
        FieldPet pet = MakePet(1000);
        Assert.That(session.Player.Tombstone!.HitsRemaining, Is.EqualTo(5));
        test.TakeSent();

        bool revived = pet.TryRevive(1000 + TombstoneRules.PET_HIT_INTERVAL_MS + 100, out string refusal);
        List<byte[]> sent = test.TakeSent();
        List<SendOp> ops = sent.Select(TestGameSession.Op).ToList();
        int revival = ops.IndexOf(SendOp.Revival);
        int tomb = ops.IndexOf(SendOp.Tombstone);

        Assert.Multiple(() => {
            Assert.That(revived, Is.True, refusal);
            Assert.That(session.Player.IsDead, Is.False);
            Assert.That(session.Player.Position, Is.EqualTo(new Vector3(40, 50, 60)), "where the player fell");
            Assert.That(revival, Is.GreaterThanOrEqualTo(0), "the owner's Revival packet");
            Assert.That(tomb, Is.GreaterThan(revival), "the Tombstone packet after the Revival packet");
            Assert.That(ops.Count(op => op == SendOp.Tombstone), Is.EqualTo(1));
        });
        // op, object id, hits left, total, hitter, pet
        byte[] packet = sent[tomb];
        Assert.Multiple(() => {
            Assert.That(BitConverter.ToInt32(packet, 2), Is.EqualTo(session.Player.ObjectId));
            Assert.That(packet[6], Is.EqualTo(0), "no hits left");
            Assert.That(packet[7], Is.EqualTo(5), "the total");
            Assert.That(BitConverter.ToInt32(packet, 8), Is.EqualTo(0), "no hitter");
            Assert.That(packet[12], Is.EqualTo(1), "the pet flag");
        });
    }

    [Test]
    public void PetRevive_OnlyOnce() {
        FieldPet pet = MakePet(1000);
        Assert.That(pet.TryRevive(1000 + TombstoneRules.PET_HIT_INTERVAL_MS + 100, out string refusal), Is.True, refusal);

        Assert.That(pet.TryRevive(1000 + 2 * TombstoneRules.PET_HIT_INTERVAL_MS + 100, out _), Is.False);
    }

    [Test]
    public void PetRevive_TooSoonIsRefused() {
        FieldPet pet = MakePet(1000);

        bool revived = pet.TryRevive(1000 + 1000, out string refusal);

        Assert.Multiple(() => {
            Assert.That(revived, Is.False);
            Assert.That(refusal, Is.EqualTo("too soon"));
            Assert.That(session.Player.IsDead, Is.True);
            Assert.That(session.Player.Tombstone!.HitsRemaining, Is.EqualTo(5));
        });
    }
}
