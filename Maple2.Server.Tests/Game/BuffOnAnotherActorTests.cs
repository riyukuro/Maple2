using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// A buff another actor gave is switched by its holder's state alone (SkillUtils.HoldsFor): its caster's death, battle mount
// or stance leaves it on, as the original's packets show for the death. An actor's own buff keeps the whole test.
public class BuffOnAnotherActorTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static BeginCondition Condition(bool dead = false, bool mount = false, int still = 0, int[]? skills = null, int[]? maps = null) {
        return new BeginCondition(0, 0, Gender.All, [], 1, 0, 0, still, false, false, dead, mount, false, true, [],
            new Dictionary<BasicAttribute, long>(), maps ?? [], [], [], skills ?? [], null, null, null, null);
    }

    private static FieldPlayer Player(int objectId, bool dead = false, bool battleMount = false) {
        var test = new TestGameSession();
        test.Start();
        FieldPlayer player = test.Session.Player;
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(player, objectId);
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(player, test.Session.Field);
        test.Session.Ride = new RideManager(test.Session);
        if (battleMount) {
            var metadata = new RideMetadata(99910241, "", new RideMetadataBasic(RideOnType.Battle, 0, 0, 0, false, 0, 0),
                new RideMetadataSpeed(1, 1, 1, 1), new Dictionary<BasicAttribute, long>());
            test.Session.Ride.Ride = new Ride(objectId, metadata, new RideOnActionBattle(metadata.Id, 1, 99910241, 1));
        }
        Die(player, dead);
        return player;
    }

    private static void Die(FieldPlayer player, bool dead) => typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(player, dead);

    private static FieldNpc Npc(int objectId) {
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(npc, objectId);
        return npc;
    }

    [Test]
    public void TheCastersDeath_LeavesTheBuffOn() {
        FieldPlayer priest = Player(1, dead: true), member = Player(2);
        BeginCondition condition = Condition();
        Assert.Multiple(() => {
            Assert.That(condition.HoldsFor(priest, member), Is.True, "on a party member");
            Assert.That(condition.HoldsFor(priest, Npc(3)), Is.True, "on a monster");
            Assert.That(condition.HoldsFor(priest, priest), Is.False, "the caster's own");
        });
    }

    [Test]
    public void TheHoldersDeath_SwitchesItOff() {
        FieldPlayer priest = Player(1), member = Player(2, dead: true);
        Assert.Multiple(() => {
            Assert.That(Condition().HoldsFor(priest, member), Is.False, "a player's");
            Assert.That(Condition().HoldsFor(Npc(3), member), Is.False, "an npc's");
            Assert.That(Condition(dead: true).HoldsFor(priest, member), Is.True, "allowDeadState");
            Assert.That(Condition(dead: true).HoldsFor(Npc(3), member), Is.True, "allowDeadState, an npc's");
        });
        Die(member, false);
        Assert.That(Condition().HoldsFor(priest, member) && Condition().HoldsFor(Npc(3), member), Is.True, "revived");
    }

    // The holder's battle mount suspends the buff (Buff.Suspended) and leaves it switched on.
    [Test]
    public void ABattleMount_SwitchesOnlyTheRidersOwnBuffOff() {
        FieldPlayer rider = Player(1, battleMount: true), member = Player(2);
        BeginCondition condition = Condition();
        Assert.Multiple(() => {
            Assert.That(condition.HoldsFor(rider, member), Is.True, "the caster rides");
            Assert.That(condition.HoldsFor(member, rider), Is.True, "the holder rides");
            Assert.That(Buff.SuspendedOnBattleMount(rider, condition), Is.True);
            Assert.That(condition.HoldsFor(rider, rider), Is.False, "the rider's own");
        });
    }

    // Standing still, a skill in play and the map are asked of the holder.
    [Test]
    public void TheHoldersState_IsTested() {
        FieldPlayer caster = Player(1), holder = Player(2);
        holder.PositionTick = new ValueTuple<System.Numerics.Vector3, long, long>(holder.Position, 0, 2000);
        BeginCondition still = Condition(still: 1500);
        Assert.Multiple(() => {
            Assert.That(still.HoldsFor(caster, holder), Is.True, "the holder stood still");
            Assert.That(still.HoldsFor(holder, caster), Is.False, "only the caster stood still");
            Assert.That(Condition(maps: [holder.Field.MapId]).HoldsFor(caster, holder), Is.True);
            Assert.That(Condition(maps: [1]).HoldsFor(caster, holder), Is.False);
        });
    }
}
