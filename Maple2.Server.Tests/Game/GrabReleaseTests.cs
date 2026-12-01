using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// SkillDamage 7: when an npc that holds a player in its grab (state 43) dies, the field is told to let the player go.
public class GrabReleaseTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Grabber = 4000;
    private TestGameSession test = null!;
    private FieldPlayer player => test.Session.Player;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        test.TakeSent();
    }

    private void Hold(ActorState state, int actorId) {
        typeof(FieldPlayer).GetField("state", Any)!.SetValue(player, state);
        typeof(FieldPlayer).GetField("<StateActorId>k__BackingField", Any)!.SetValue(player, actorId);
    }

    private List<byte[]> SkillDamages() => test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.SkillDamage).ToList();

    [Test]
    public void HeldPlayerIsReleased() {
        Hold(ActorState.GrabTarget, Grabber);
        GrabReleaseRules.OnGrabberDeath(test.Session.Field!, Grabber);

        List<byte[]> sent = SkillDamages();
        Assert.That(sent, Has.Count.EqualTo(1));
        // op, mode 7, grabber, count, player.
        Assert.That(sent[0].Length, Is.EqualTo(2 + 1 + 4 + 4 + 4));
        Assert.That(sent[0][2], Is.EqualTo(7));
        Assert.That(BitConverter.ToInt32(sent[0], 3), Is.EqualTo(Grabber));
        Assert.That(BitConverter.ToInt32(sent[0], 7), Is.EqualTo(1));
        Assert.That(BitConverter.ToInt32(sent[0], 11), Is.EqualTo(player.ObjectId));
        Assert.That(sent[0], Is.EqualTo(SkillDamagePacket.GrabRelease(Grabber, [player.ObjectId]).ToArray()));
    }

    // Held by another npc, or in another state that names this npc (a hold): nothing is sent.
    [TestCase(ActorState.GrabTarget, Grabber + 1)]
    [TestCase(ActorState.Hold, Grabber)]
    public void OthersAreLeftAlone(ActorState state, int actorId) {
        Hold(state, actorId);
        GrabReleaseRules.OnGrabberDeath(test.Session.Field!, Grabber);
        Assert.That(SkillDamages(), Is.Empty);
    }
}

// The release goes out before the grabber's NpcControl Dead: a held client whose grabber is dead leaves the grab by
// falling (StateGrabTarget::vfunc_3, statedatagrabtarget.cpp:118-128, state 5), so a release that comes after the death
// finds the player no longer held and SkillDamage 7's return to state 1 (scenestategame.cpp:7128) never happens.
public class GrabberDeathOrderTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Dead_A"];

    private void RemoveNow() {
        Assert.That(Field.Mobs.ContainsKey(npc.ObjectId) || Field.Npcs.ContainsKey(npc.ObjectId), Is.True);
        // The test field is built without its constructor.
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField(nameof(Field.NpcEffects), Any)!.SetValue(Field,
            new System.Collections.Concurrent.ConcurrentDictionary<int, (string NifPath, bool IsOutline, float Scale, float RotateZ)>());
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetMethod("RemoveNpcNow", Any)!.Invoke(Field, [npc.ObjectId]);
    }

    [Test]
    public void ReleaseGoesOutBeforeTheDeath() {
        StartCaster(Rig);
        FieldPlayer player = test.Session.Player;
        typeof(FieldPlayer).GetField("state", Any)!.SetValue(player, ActorState.GrabTarget);
        typeof(FieldPlayer).GetField("<StateActorId>k__BackingField", Any)!.SetValue(player, npc.ObjectId);

        var property = (SkillMetadataProperty) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(1, 1, null, property, null!, null!);
        SkillMetadataAttack attack = Attack("p0") with {
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 1_000_000,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        npc.ApplyDamage(player, new DamageRecord(skill, attack), attack);
        test.TakeSent();
        // The death is taken at the npc's next update.
        npc.Update(Environment.TickCount64);

        List<byte[]> sent = test.TakeSent();
        byte[] release = SkillDamagePacket.GrabRelease(npc.ObjectId, [player.ObjectId]).ToArray();
        int releaseAt = sent.FindIndex(packet => packet.SequenceEqual(release));
        int deadAt = sent.FindIndex(packet => TestGameSession.Op(packet) == SendOp.NpcControl);
        Assert.Multiple(() => {
            Assert.That(npc.IsDead, Is.True);
            Assert.That(releaseAt, Is.GreaterThanOrEqualTo(0), "the release is sent");
            Assert.That(deadAt, Is.GreaterThanOrEqualTo(0), "the death is sent");
            Assert.That(releaseAt, Is.LessThan(deadAt), "the release comes first");
        });
    }

    // A grabber taken away alive (a trigger's DestroyMonster, a RemoveMe node): the held client would fall when the
    // grabber's object goes (statedatagrabtarget.cpp:118-128), so the release goes out before the removal.
    [Test]
    public void ReleaseGoesOutBeforeALiveGrabbersRemoval() {
        StartCaster(Rig);
        FieldPlayer player = test.Session.Player;
        typeof(FieldPlayer).GetField("state", Any)!.SetValue(player, ActorState.GrabTarget);
        typeof(FieldPlayer).GetField("<StateActorId>k__BackingField", Any)!.SetValue(player, npc.ObjectId);
        RemoveNow();

        List<byte[]> sent = test.TakeSent();
        byte[] release = SkillDamagePacket.GrabRelease(npc.ObjectId, [player.ObjectId]).ToArray();
        int releaseAt = sent.FindIndex(packet => packet.SequenceEqual(release));
        int removeAt = sent.FindIndex(packet => TestGameSession.Op(packet) == SendOp.FieldRemoveNpc);
        Assert.Multiple(() => {
            Assert.That(releaseAt, Is.GreaterThanOrEqualTo(0), "the release is sent");
            Assert.That(removeAt, Is.GreaterThanOrEqualTo(0), "the removal is sent");
            Assert.That(releaseAt, Is.LessThan(removeAt), "the release comes first");
        });
    }

    // A dead grabber sent its release at its death; the corpse's removal does not send it again.
    [Test]
    public void DeadGrabbersRemovalSendsNoSecondRelease() {
        StartCaster(Rig);
        FieldPlayer player = test.Session.Player;
        typeof(FieldPlayer).GetField("state", Any)!.SetValue(player, ActorState.GrabTarget);
        typeof(FieldPlayer).GetField("<StateActorId>k__BackingField", Any)!.SetValue(player, npc.ObjectId);
        typeof(Actor<Maple2.Model.Game.Npc>).GetProperty(nameof(FieldNpc.IsDead), Any)!.SetValue(npc, true);
        RemoveNow();

        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.SkillDamage), Is.EqualTo(0));
    }
}
