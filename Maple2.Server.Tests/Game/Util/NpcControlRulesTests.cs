using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class NpcControlRulesTests {
    private static SkillMetadataPush Push(float distance, float duration, int down = 0, float up = 0) =>
        new(Type: 1, EaseType: 1, ApplyField: 1, Distance: distance, UpDistance: up, Down: down, Fall: false, Duration: duration, Probability: 1, Priority: 0, PriorityHitImmune: 0);

    [Test]
    public void HitStateNeedsImmuneBreakAboveHitImmune() {
        Assert.That(NpcControlRules.HitReacts(5, 1, 1, false, ActorState.Idle), Is.True);
        Assert.That(NpcControlRules.HitReacts(5, 1, 2, false, ActorState.Walk), Is.True);
        Assert.That(NpcControlRules.HitReacts(1, 1, 1, true, ActorState.Idle), Is.False);
        Assert.That(NpcControlRules.HitReacts(0, 1, 1, true, ActorState.Idle), Is.False);
        Assert.That(NpcControlRules.HitReacts(5, 99, 1, true, ActorState.Idle), Is.False);
        Assert.That(NpcControlRules.HitReacts(5, 98, 1, true, ActorState.Idle), Is.False);
        Assert.That(NpcControlRules.HitReacts(0, -1, 1, false, ActorState.Idle), Is.True);
        // class 3 and up: never
        Assert.That(NpcControlRules.HitReacts(5, 1, 3, true, ActorState.Idle), Is.False);
        Assert.That(NpcControlRules.HitReacts(5, 1, 7, true, ActorState.Idle), Is.False);
    }

    [Test]
    public void OnlyAPushHitBreaksACastOrTheHold() {
        Assert.That(NpcControlRules.HitReacts(5, 1, 1, false, ActorState.PcSkill), Is.False);
        Assert.That(NpcControlRules.HitReacts(5, 1, 1, true, ActorState.PcSkill), Is.True);
        Assert.That(NpcControlRules.HitReacts(5, 1, 1, false, ActorState.Hit), Is.False);
        Assert.That(NpcControlRules.HitReacts(5, 1, 1, true, ActorState.Hit), Is.True);
        foreach (ActorState state in new[] { ActorState.Spawn, ActorState.Regen, ActorState.Stun, ActorState.Dead }) {
            Assert.That(NpcControlRules.HitReacts(5, 1, 1, true, state), Is.False);
        }
    }

    private static NpcControlRules.HitSource From(Vector3 origin, Vector3? forward = null) =>
        new(origin, origin, forward ?? new Vector3(0, 1, 0));

    [Test]
    public void PushGoesAwayFromTheSourceOnTheGround() {
        Assert.That(NpcControlRules.PushOffset(1, From(new Vector3(0, 0, 0)), new Vector3(300, 0, 150), 50), Is.EqualTo(new Vector3(50, 0, 0)));
        Vector3 offset = NpcControlRules.PushOffset(1, From(new Vector3(100, 100, 0)), new Vector3(400, 500, 0), 150);
        Assert.That(offset.X, Is.EqualTo(90).Within(0.01));
        Assert.That(offset.Y, Is.EqualTo(120).Within(0.01));
        Assert.That(offset.Z, Is.EqualTo(0));
        // on the source point, or no distance: no move
        Assert.That(NpcControlRules.PushOffset(1, From(new Vector3(5, 5, 0)), new Vector3(5, 5, 90), 50), Is.EqualTo(default(Vector3)));
        Assert.That(NpcControlRules.PushOffset(1, From(new Vector3(0, 0, 0)), new Vector3(300, 0, 0), 0), Is.EqualTo(default(Vector3)));
    }

    // Type 2 pulls toward the origin, stopping 150 short of the attacker; one nearer than that is put back out.
    [Test]
    public void PullTypeTwoStopsShortOfTheAttacker() {
        var origin = new Vector3(0, 0, 0);
        Assert.That(NpcControlRules.PushOffset(2, From(origin), new Vector3(500, 0, 0), 200), Is.EqualTo(new Vector3(-200, 0, 0)));
        Vector3 offset = NpcControlRules.PushOffset(2, From(origin), new Vector3(250, 0, 0), 200);
        Assert.That(offset.X, Is.EqualTo(-100).Within(0.01));
        offset = NpcControlRules.PushOffset(2, From(origin), new Vector3(100, 0, 0), 200);
        Assert.That(offset.X, Is.EqualTo(50).Within(0.01));
        Assert.That(NpcControlRules.PushOffset(2, From(origin), new Vector3(150, 0, 0), 200), Is.EqualTo(default(Vector3)));
        // the 150 is measured from the attacker, the direction from the origin
        offset = NpcControlRules.PushOffset(2, new NpcControlRules.HitSource(origin, new Vector3(400, 0, 0), default), new Vector3(500, 0, 0), 200);
        Assert.That(offset.X, Is.EqualTo(50).Within(0.01)); // 100 from the attacker: put back out to 150
    }

    // Type 4 pulls the npc all the way to the origin, whatever pushdistance says.
    [Test]
    public void PullTypeFourGoesToTheOrigin() {
        Vector3 offset = NpcControlRules.PushOffset(4, From(new Vector3(100, 100, 0)), new Vector3(400, 500, 90), 10);
        Assert.That(offset.X, Is.EqualTo(-300).Within(0.01));
        Assert.That(offset.Y, Is.EqualTo(-400).Within(0.01));
        Assert.That(offset.Z, Is.EqualTo(0));
    }

    // Type 5 pushes along the attacker's facing, not away from it.
    [Test]
    public void PushTypeFiveFollowsTheAttackersFacing() {
        Vector3 offset = NpcControlRules.PushOffset(5, From(new Vector3(0, 0, 0), new Vector3(0, 1, 0)), new Vector3(300, 0, 0), 120);
        Assert.That(offset.X, Is.EqualTo(0).Within(0.01));
        Assert.That(offset.Y, Is.EqualTo(120).Within(0.01));
    }

    // Type 5 takes the record's push direction: a region's from the packet, a cast's only for an attack whose hit comes
    // from its arrow (attackMethodType 1), as the packet's whole numbers unitized; else the caster's facing.
    [Test]
    public void PushTypeFiveDirectionIsTheRecordsOrTheCastersFacing() {
        var front = new Vector3(1, 0, 0);
        Assert.That(NpcControlRules.PushFiveDirection(false, 0, new Vector3(0, 1, 0), front), Is.EqualTo(front));
        Assert.That(NpcControlRules.PushFiveDirection(false, 1, new Vector3(0, 1, 0), front), Is.EqualTo(new Vector3(0, 1, 0)));
        Vector3 diagonal = NpcControlRules.PushFiveDirection(false, 1, new Vector3(0.6f, 0.8f, 0), front);
        Assert.That(diagonal.X, Is.EqualTo(MathF.Sqrt(0.5f)).Within(0.001)); // (1, 1, 0) on the wire
        Assert.That(diagonal.Y, Is.EqualTo(MathF.Sqrt(0.5f)).Within(0.001));
        Assert.That(NpcControlRules.PushFiveDirection(false, 1, new Vector3(0.3f, 0.2f, 0), front), Is.EqualTo(front)); // zero on the wire
        Vector3 region = NpcControlRules.PushFiveDirection(true, 0, new Vector3(0.6f, 0.8f, 0), front);
        Assert.That(region.X, Is.EqualTo(0.6f).Within(0.001));
        Assert.That(region.Y, Is.EqualTo(0.8f).Within(0.001));
        Assert.That(NpcControlRules.PushFiveDirection(true, 0, Vector3.Zero, front), Is.EqualTo(front));
    }

    // A region whose caster sits at the map origin (a trigger's field actor): the client finds no attacker object, so
    // a type 5 push with no direction of its own has no facing to fall back to and the npc does not move.
    [Test]
    public void ARegionWithNoAttackerHasNoFacingToFallBackTo() {
        var front = new Vector3(1, 0, 0);
        NpcControlRules.HitSource none = NpcControlRules.Source(900, 0, Vector3.Zero, Vector3.Zero, new Vector3(100, 0, 0),
            Vector3.Zero, Vector3.Zero, front, 0);
        Assert.That((none.Attacker, none.Forward), Is.EqualTo(((Vector3?) null, Vector3.Zero)));
        Assert.That(NpcControlRules.PushOffset(5, none, new Vector3(100, 0, 0), 100), Is.EqualTo(default(Vector3)));
        NpcControlRules.HitSource caster = NpcControlRules.Source(900, 1, Vector3.Zero, Vector3.Zero, new Vector3(100, 0, 0),
            Vector3.Zero, new Vector3(50, 0, 0), front, 0);
        Assert.That((caster.Attacker, caster.Forward), Is.EqualTo(((Vector3?) new Vector3(50, 0, 0), front)));
    }

    // Type 6 pushes along -forward of the record's facing read as angles: (-sin z, cos z); a region's facing is zero.
    [Test]
    public void PushTypeSixFollowsMinusTheFacing() {
        Vector3 offset = NpcControlRules.PushOffset(6, From(new Vector3(0, 0, 0)), new Vector3(300, 0, 0), 100);
        Assert.That(offset.X, Is.EqualTo(0).Within(0.01));
        Assert.That(offset.Y, Is.EqualTo(100).Within(0.01));
        var turned = new NpcControlRules.HitSource(default, default, default, new Vector3(0, 0, 90));
        offset = NpcControlRules.PushOffset(6, turned, new Vector3(300, 0, 0), 100);
        Assert.That(offset.X, Is.EqualTo(-100).Within(0.01));
        Assert.That(offset.Y, Is.EqualTo(0).Within(0.01));
        Assert.That(NpcControlRules.HitFacing(true, new Vector3(0, 0, 90)), Is.EqualTo(Vector3.Zero));
        Assert.That(NpcControlRules.HitFacing(false, new Vector3(0.6f, 0.4f, 0)), Is.EqualTo(new Vector3(1, 0, 0)));
    }

    // Types 1, 2 and 4 measure from the record's origin: a cast's packet position (the impact), a region's per-target one cut to shorts.
    [Test]
    public void HitOriginIsWhatThePacketCarries() {
        Assert.That(NpcControlRules.HitOrigin(false, new Vector3(100.4f, 200.6f, 10), new Vector3(5, 5, 5)), Is.EqualTo(new Vector3(100, 201, 10)));
        Assert.That(NpcControlRules.HitOrigin(true, new Vector3(100, 200, 10), new Vector3(5.5f, -5.7f, 5.9f)), Is.EqualTo(new Vector3(5, -5, 5)));
    }

    // Types 3 and -1 leave the client's direction zero: no move.
    [Test]
    public void OtherPushTypesDoNotMove() {
        foreach (int type in new[] { 3, -1, 0 }) {
            Assert.That(NpcControlRules.PushOffset(type, From(new Vector3(0, 0, 0)), new Vector3(300, 0, 0), 100), Is.EqualTo(default(Vector3)), $"type {type}");
        }
    }

    [Test]
    public void HitEntryCarriesPauseTimePushTimeAndDown() {
        Assert.That(NpcControlRules.Hit(7, 0.1f, Push(50, 0.1f), true), Is.EqualTo(new NpcControlRules.HitEntry(7, 0.1f, 0.1f, 0, false)));
        Assert.That(NpcControlRules.Hit(7, 0.8f, Push(150, 0.5f), true), Is.EqualTo(new NpcControlRules.HitEntry(7, 0.8f, 0.5f, 0, false)));
        Assert.That(NpcControlRules.Hit(8, 0.3f, Push(150, 0.4f, down: 1), true), Is.EqualTo(new NpcControlRules.HitEntry(8, 0.3f, 0.4f, 0, true)));
        // a push that did not move the npc: push time 0
        Assert.That(NpcControlRules.Hit(7, 0.1f, Push(50, 0.1f), false), Is.EqualTo(new NpcControlRules.HitEntry(7, 0.1f, 0, 0, false)));
        // no push
        Assert.That(NpcControlRules.Hit(7, 0, null, false), Is.EqualTo(new NpcControlRules.HitEntry(7, 0, 0, 0, false)));
    }

    [Test]
    public void HitStateGoesOutOnceThenStateNone() {
        var entry = new NpcControlRules.HitEntry(7, 0.1f, 0.1f, 0, false);
        Assert.That(NpcControlRules.WireState(ActorState.Hit, true), Is.EqualTo(ActorState.Hit));
        Assert.That((byte) ActorState.Hit, Is.EqualTo(13));
        Assert.That(NpcControlRules.WireSequence(ActorState.Hit, 3, entry), Is.EqualTo(7));
        Assert.That(NpcControlRules.WireState(ActorState.Hit, false), Is.EqualTo(ActorState.None));
        Assert.That(NpcControlRules.WireSequence(ActorState.Hit, 3, null), Is.EqualTo(-1));
        Assert.That(NpcControlRules.WireState(ActorState.PcSkill, false), Is.EqualTo(ActorState.None));
        Assert.That(NpcControlRules.WireSequence(ActorState.Idle, 3, null), Is.EqualTo(3));
        Assert.That(NpcControlRules.WireSequence(ActorState.Stun, 3, null), Is.EqualTo(-1));
    }

    [Test]
    public void HoldIsTheLaterOfTheSequenceAndThePush() {
        Assert.That(NpcControlRules.HitHold(0.333f, 1, 0.1f, 0, 0), Is.EqualTo(333).Within(1));
        Assert.That(NpcControlRules.HitHold(0.4f, 2, 0, 0, 0), Is.EqualTo(200).Within(1));
        Assert.That(NpcControlRules.HitHold(0.33f, 1, 0.5f, 0.8f, 0), Is.EqualTo(1300).Within(1)); // pause + push outlasts the sequence
        Assert.That(NpcControlRules.HitHold(0.5f, 0, 0.2f, 0.1f, 1f), Is.EqualTo(1500).Within(1)); // the get-up sequence follows
    }

    // A hit added by the damage thread does nothing until the field thread applies it in the next update.
    [Test]
    public void HitIsAppliedOnlyByTheNextUpdate() {
        var pending = new NpcControlRules.PendingHits();
        var applied = new List<Vector3>();

        pending.Add(From(new Vector3(1, 0, 0)), null!);
        pending.Add(From(new Vector3(2, 0, 0)), null!);
        Assert.That(applied, Is.Empty);

        int count = pending.Apply((source, _) => {
            applied.Add(source.Origin);
            pending.Add(From(new Vector3(9, 0, 0)), null!); // a hit dealt while applying waits for the update after
            return source.Origin.X > 1;
        });
        Assert.That(applied.Select(source => source.X), Is.EqualTo(new[] { 1f, 2f }));
        Assert.That(count, Is.EqualTo(1));

        applied.Clear();
        Assert.That(pending.Apply((source, _) => { applied.Add(source.Origin); return true; }), Is.EqualTo(2));
        Assert.That(pending.Apply((_, _) => true), Is.Zero);
    }

    [Test]
    public void HitsFromManyThreadsAllArrive() {
        var pending = new NpcControlRules.PendingHits();
        Parallel.For(0, 8, thread => {
            for (int i = 0; i < 500; i++) {
                pending.Add(From(new Vector3(thread, i, 0)), null!);
            }
        });

        var seen = new HashSet<Vector3>();
        Assert.That(pending.Apply((source, _) => seen.Add(source.Origin)), Is.EqualTo(4000));
    }

    [Test]
    public void BattleFlagOnlyInBattleOrStunned() {
        Assert.That(NpcControlRules.Flags(false, false), Is.EqualTo(0));
        Assert.That(NpcControlRules.Flags(true, false), Is.EqualTo(2));
        Assert.That(NpcControlRules.Flags(false, true), Is.EqualTo(2));
        Assert.That(NpcControlRules.Flags(true, true), Is.EqualTo(2));
    }

    [Test]
    public void CastGoesOutAsStateNone() {
        Assert.That(NpcControlRules.WireState(ActorState.PcSkill), Is.EqualTo(ActorState.None));
        Assert.That((byte) NpcControlRules.WireState(ActorState.PcSkill), Is.EqualTo(0));
        foreach (ActorState state in new[] { ActorState.Idle, ActorState.Walk, ActorState.Jump, ActorState.Stun, ActorState.Talk, ActorState.Regen, ActorState.Spawn }) {
            Assert.That(NpcControlRules.WireState(state), Is.EqualTo(state));
        }
        Assert.That((byte) ActorState.Stun, Is.EqualTo(18));
    }

    [Test]
    public void EmoteGoesOutAsIdle() {
        Assert.That(NpcControlRules.WireState(ActorState.Emotion), Is.EqualTo(ActorState.Idle));
        Assert.That(NpcControlRules.WireState(ActorState.EmotionIdle), Is.EqualTo(ActorState.Idle));
        Assert.That(NpcControlRules.WireState(ActorState.Emotion, false, true), Is.EqualTo(ActorState.Idle));
        Assert.That((byte) NpcControlRules.WireState(ActorState.Emotion), Is.EqualTo(1));
    }

    [Test]
    public void WalkInBattleGoesOutAsStateNone() {
        Assert.That(NpcControlRules.WireState(ActorState.Walk, false, true), Is.EqualTo(ActorState.None));
        Assert.That(NpcControlRules.WireState(ActorState.Walk, false, false), Is.EqualTo(ActorState.Walk));
        Assert.That(NpcControlRules.WireState(ActorState.Walk, false), Is.EqualTo(ActorState.Walk));
        Assert.That(NpcControlRules.WireState(ActorState.Idle, false, true), Is.EqualTo(ActorState.Idle));
        Assert.That(NpcControlRules.WireState(ActorState.Hit, true, true), Is.EqualTo(ActorState.Hit));
        Assert.That(NpcControlRules.WireState(ActorState.Hit, false, true), Is.EqualTo(ActorState.None));
        Assert.That(NpcControlRules.WireState(ActorState.Spawn, false, true), Is.EqualTo(ActorState.Spawn));
    }

    [Test]
    public void JumpEntrySetsTheRotateBit() {
        Assert.That(NpcControlRules.JumpFlags(NpcControlRules.Flags(true, false)), Is.EqualTo(3));
        Assert.That(NpcControlRules.JumpFlags(NpcControlRules.Flags(false, false)), Is.EqualTo(1));
    }

    [Test]
    public void SpawnAndRegenRepeatsKeepTheSerial() {
        Assert.That(NpcControlRules.KeepsSerial(ActorState.Spawn, ActorState.Spawn), Is.True);
        Assert.That(NpcControlRules.KeepsSerial(ActorState.Regen, ActorState.Regen), Is.True);
        Assert.That(NpcControlRules.KeepsSerial(ActorState.Spawn, null), Is.False);
        Assert.That(NpcControlRules.KeepsSerial(ActorState.Regen, ActorState.Spawn), Is.False);
        Assert.That(NpcControlRules.KeepsSerial(ActorState.Idle, ActorState.Regen), Is.False);
        Assert.That(NpcControlRules.KeepsSerial(ActorState.Idle, ActorState.Idle), Is.False);
        Assert.That(NpcControlRules.KeepsSerial(ActorState.Walk, ActorState.Walk), Is.False);
    }

    [Test]
    public void SpawnStateTakesThePointsSequenceAndHoldsPastTheClientsDelay() {
        Assert.That(NpcControlRules.SpawnSequence("Regen_A"), Is.EqualTo("Regen_A"));
        Assert.That(NpcControlRules.SpawnSequence(""), Is.EqualTo("Walk_A"));
        Assert.That(NpcControlRules.SpawnSequence(null!), Is.EqualTo("Walk_A"));
        Assert.That(NpcControlRules.SpawnHold(1.5f), Is.EqualTo(1900));
        Assert.That(NpcControlRules.SpawnHold(0), Is.EqualTo(400));
    }

    [Test]
    public void TheSpawnStateEndsWithAStateZeroEntryOnItsSerialAndNoSequence() {
        // the entry ending the spawn: state 0, sequence -1, the spawn's serial
        Assert.That(NpcControlRules.WireState(ActorState.Spawn, false, false, spawnEnd: true), Is.EqualTo(ActorState.None));
        Assert.That(NpcControlRules.KeepsSerial(ActorState.None, ActorState.Spawn, spawnEnd: true), Is.True);
        Assert.That(NpcControlRules.SpawnSequenceId(true, true, 12), Is.EqualTo(-1));
        // the spawn entries before it: state 17 with the playing sequence, or -1 when the model lacks it
        Assert.That(NpcControlRules.WireState(ActorState.Spawn, false, false), Is.EqualTo(ActorState.Spawn));
        Assert.That(NpcControlRules.SpawnSequenceId(true, false, 12), Is.EqualTo(12));
        Assert.That(NpcControlRules.SpawnSequenceId(false, false, 12), Is.EqualTo(-1));
        // a state 0 entry after the spawn that is not its end (a cast) takes a new serial, as do the idle after the end
        // and a state 0 entry after anything else
        Assert.That(NpcControlRules.KeepsSerial(ActorState.None, ActorState.Spawn), Is.False);
        Assert.That(NpcControlRules.KeepsSerial(ActorState.Idle, ActorState.None), Is.False);
        Assert.That(NpcControlRules.KeepsSerial(ActorState.None, ActorState.Idle, spawnEnd: true), Is.False);
        // other states are not touched by the flag
        Assert.That(NpcControlRules.WireState(ActorState.Idle, false, false, spawnEnd: true), Is.EqualTo(ActorState.Idle));
    }

    [Test]
    public void StunIsSentWithoutASequence() {
        Assert.That(NpcControlRules.WireSequence(ActorState.Stun, 12), Is.EqualTo(-1));
        Assert.That(NpcControlRules.WireSequence(ActorState.Idle, 12), Is.EqualTo(12));
        Assert.That(NpcControlRules.WireSequence(ActorState.None, 12), Is.EqualTo(12));
    }

    [Test]
    public void SummonReviveIsSentWithoutASequence() {
        // StateSummonRevive (state 48) plays its own motion: Tired_A while the owner cannot revive.
        Assert.That((byte) ActorState.SummonRevive, Is.EqualTo(48));
        Assert.That(NpcControlRules.WireSequence(ActorState.SummonRevive, 12), Is.EqualTo(-1));
        Assert.That(NpcControlRules.WireSequence(ActorState.SummonRevive, 12, null), Is.EqualTo(-1));
    }

    [Test]
    public void SkillCastIsSentWithoutASequence() {
        // SkillUse drives StateSkill on the client; NpcControl during a cast sends state 0 with sequence -1.
        Assert.That(NpcControlRules.WireSequence(ActorState.PcSkill, 12), Is.EqualTo(-1));
        Assert.That(NpcControlRules.WireSequence(ActorState.PcSkill, 12, null), Is.EqualTo(-1));
    }

    // The client's npc enters its stun state for every nonzero stun value of an enabled buff (AdditionalCliList::
    // FUN_1409713b0): 1 to 8 and 99 are the values in the data.
    [Test]
    public void EveryNonzeroStunValueStuns() {
        Assert.That(NpcControlRules.Stuns(0), Is.False);
        foreach (int stun in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 99 }) {
            Assert.That(NpcControlRules.Stuns(stun), Is.True, $"stun {stun}");
        }
    }
}
