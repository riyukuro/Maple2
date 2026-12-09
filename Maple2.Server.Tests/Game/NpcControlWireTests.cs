using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

// End-to-end runtime checks for NpcControl wire shape and cadence:
// - chase catch-up stop hold against a moving target and 2-tick stuck debounce during cast dashes;
// - skill-cast NpcControl blocks carry state 0, sequence -1;
// - final moving block before a MoveTo stop clamps velocity to remaining distance / send interval (patrol corners keep full speed);
// - boss idle/patrol cadence (~200 ms), friendly moving cadence (~300 ms vs 400 ms idle);
// - dead/corpse heartbeat (state 0, sequence -1 every 200 ms, skipped on empty fields);
// - standing facing changes via Transform.LookTo send promptly.
[NonParallelizable]
public class NpcControlWireTests : NpcCastFixture {
    private const int Step = 15;
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A", "Attack_01_A", "Dead_A"];
    private static readonly Dictionary<string, (string Name, float Time)[]> EndKeys =
        Rig.ToDictionary(name => name, _ => new[] { ("end", 1f) });

    private readonly record struct WireBlock(long Tick, byte Flags, Vector3 Position, short Rotation, Vector3 Velocity,
        short AnimSpeed, byte State, short Sequence, ushort Serial);

    private static List<WireBlock> ParseControls(IReadOnlyList<byte[]> packets, long tick, bool boss) {
        var blocks = new List<WireBlock>();
        foreach (byte[] raw in packets) {
            var reader = new ByteReader(raw, 0);
            if (reader.Read<SendOp>() != SendOp.NpcControl) {
                continue;
            }
            short count = reader.ReadShort();
            for (int i = 0; i < count; i++) {
                int size = (ushort) reader.ReadShort();
                var buf = new ByteReader(reader.ReadBytes(size), 0);
                _ = buf.ReadInt();
                byte flags = buf.ReadByte();
                var pos = new Vector3(buf.ReadShort(), buf.ReadShort(), buf.ReadShort());
                short rot = buf.ReadShort();
                var vel = new Vector3(buf.ReadShort(), buf.ReadShort(), buf.ReadShort());
                short animSpeed = buf.ReadShort();
                if (boss) {
                    _ = buf.ReadInt();
                }
                byte state = buf.ReadByte();
                short seq = buf.ReadShort();
                var serial = (ushort) buf.ReadShort();
                blocks.Add(new WireBlock(tick, flags, pos, rot, vel, animSpeed, state, seq, serial));
            }
        }
        return blocks;
    }

    private List<WireBlock> Tick(long ms, Vector3 playerStep = default, bool boss = false) {
        var blocks = new List<WireBlock>();
        test.TakeSent();
        for (long t = 0; t < ms; t += Step) {
            long tick = Field.FieldTick + Step;
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            test.Session.Player.Position += playerStep;
            npc.Update(tick);
            blocks.AddRange(ParseControls(test.TakeSent(), tick, boss));
        }
        return blocks;
    }

    private void EndBattle() {
        npc.BattleState.CanBattle = false;
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
    }

    // A push slides: the hit's block goes out where the npc stood, with the velocity that takes it to the push's end in
    // the push's time (retail KMS2 sends 40 of 40 push hits so, GMS2 1296 of 1381; the client moves the npc by the
    // velocity until the next block), the npc gets there over that time, and the block at the end has no velocity.
    // Before, the hit's block put the npc at the end with no velocity and the client drew it there at once.
    [Test]
    public void Push_TheHitBlockStartsASlideToTheEnd() {
        StartPushed();
        QueuePush();

        List<WireBlock> blocks = Tick(195);
        float midway = npc.Position.X;
        blocks.AddRange(Tick(800));

        Assert.That(blocks, Is.Not.Empty);
        WireBlock hit = blocks[0];
        WireBlock last = blocks[^1];
        Assert.Multiple(() => {
            Assert.That(hit.State, Is.EqualTo((byte) ActorState.Hit), "the hit's block");
            Assert.That(hit.Position.X, Is.EqualTo(1000).Within(2), "where the npc stood");
            Assert.That(hit.Velocity.X, Is.EqualTo(200 / 0.4f).Within(2), "to the end in the push's time");
            Assert.That(midway, Is.InRange(1050f, 1150f), "on the way after 180 ms");
            Assert.That(npc.Position.X, Is.EqualTo(1200).Within(1), "at the end");
            Assert.That(last.Position.X, Is.EqualTo(1200).Within(2));
            Assert.That(last.Velocity, Is.EqualTo(Vector3.Zero));
            Assert.That(last.State, Is.EqualTo((byte) 0), "the end's entry is state 0");
            Assert.That(last.Sequence, Is.EqualTo((short) -1), "with sequence -1");
        });
        Assert.That(test.Errors, Is.Empty);
    }

    private void StartPushed() {
        StartCaster([.. Rig, "Damg_A", "Damg_B"], EndKeys);
        npc.Position = new Vector3(1000, 0, 0);
    }

    // A push of 200 along +X in 0.4 s.
    private void QueuePush() {
        var push = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            HitImmuneBreak = 100_000,
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 1, HitSpeed: 1, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false,
                Push: new SkillMetadataPush(Type: 1, EaseType: 1, ApplyField: 1, Distance: 200, UpDistance: 0, Down: 0,
                    Fall: false, Duration: 0.4f, Probability: 1, Priority: 0, PriorityHitImmune: 0)),
        };
        npc.MovementState.QueueHit(new NpcControlRules.HitSource(Vector3.Zero, Vector3.Zero, Vector3.UnitX), push);
    }

    // A second push during a slide starts where the first one has got to: its hit block goes out there with the new
    // slide's velocity, and the npc ends a push's distance further on.
    [Test]
    public void Push_ASecondPushStartsWhereTheSlideHasGot() {
        StartPushed();
        QueuePush();
        Tick(100);
        QueuePush();
        List<WireBlock> blocks = Tick(100);
        blocks.AddRange(Tick(800));

        Assert.That(blocks, Is.Not.Empty);
        WireBlock hit = blocks[0];
        WireBlock last = blocks[^1];
        Assert.Multiple(() => {
            Assert.That(hit.State, Is.EqualTo((byte) ActorState.Hit), "the second hit's block");
            Assert.That(hit.Position.X, Is.InRange(1040f, 1060f), "where the first slide had got to");
            Assert.That(hit.Velocity.X, Is.EqualTo(200 / 0.4f).Within(2));
            Assert.That(npc.Position.X, Is.EqualTo(hit.Position.X + 200).Within(2), "a push further on");
            Assert.That(last.Position.X, Is.EqualTo(hit.Position.X + 200).Within(2));
            Assert.That(last.Velocity, Is.EqualTo(Vector3.Zero));
        });
        Assert.That(test.Errors, Is.Empty);
    }

    // A place the npc is put at during a slide (a trigger's move, a teleport) ends the slide there. Before, the slide
    // went on from where it was and put the npc back at the push's end.
    [Test]
    public void Push_APlaceDuringTheSlideEndsIt() {
        StartPushed();
        QueuePush();
        Tick(100);
        npc.PlaceAt(new Vector3(3000, 0, 0));
        List<WireBlock> blocks = Tick(800);

        Assert.That(blocks, Is.Not.Empty);
        WireBlock last = blocks[^1];
        Assert.Multiple(() => {
            Assert.That(npc.Position.X, Is.EqualTo(3000).Within(1), "at the place");
            Assert.That(last.Position.X, Is.EqualTo(3000).Within(2));
            Assert.That(last.Velocity, Is.EqualTo(Vector3.Zero));
        });
        Assert.That(test.Errors, Is.Empty);
    }

    [Test]
    public void Chase_CatchUpToMovingTarget_HoldsStopBlock() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 260, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Rig, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_CatchUp.xml", [], [
                new TraceNode("trace", [
                    new StandbyNode("standby", [], 45, 0, "", Vector3.Zero, 1, 0, 0, false),
                ], 4000, 0, "", 0, 200, 0, 0, false),
            ], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_CatchUp.xml"));
        // Player starts 500 units ahead and moves away at 180 u/s: mob (260 u/s) catches up, briefly enters reach, then chases again.
        test.Session.Player.Position = npc.Position + new Vector3(-500, 0, 0);

        List<WireBlock> blocks = Tick(10_000, new Vector3(-180f * Step / 1000f, 0, 0));
        int firstMove = blocks.FindIndex(b => b.Velocity.LengthSquared() > 1);
        Assert.That(firstMove, Is.GreaterThanOrEqualTo(0), "mob started chasing");

        // Count short (< 250 ms) moving -> stop -> moving blips after the chase begins.
        int shortHalts = 0;
        long? stoppedAt = null;
        for (int i = firstMove + 1; i < blocks.Count; i++) {
            bool mov = blocks[i].Velocity.LengthSquared() > 1;
            bool prevMov = blocks[i - 1].Velocity.LengthSquared() > 1;
            if (prevMov && !mov) {
                stoppedAt = blocks[i].Tick;
            } else if (!prevMov && mov && stoppedAt is { } st) {
                if (blocks[i].Tick - st < 250) {
                    shortHalts++;
                }
                stoppedAt = null;
            }
        }
        Assert.That(shortHalts, Is.EqualTo(0), "catch-up against a moving target holds the short Attack_Idle_A stop");
    }

    [Test]
    public void Chase_FromTargetTurnaround_HoldsStopBlock() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 300, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Rig, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_RunawayTrace.xml", [], [
                new RunawayNode("runaway", [
                    new StandbyNode("standby", [], 45, 0, "", Vector3.Zero, 1, 0, 0, false),
                    new TraceNode("trace", [], 2000, 0, "", 0, 150, 0, 0, false),
                ], "", 0, 400, 2000, Vector3.Zero, 0, 0),
            ], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_RunawayTrace.xml"));
        test.Session.Player.Position = npc.Position + new Vector3(-100, 0, 0);

        List<WireBlock> blocks = Tick(4000);
        int firstMove = blocks.FindIndex(b => b.Velocity.LengthSquared() > 1);
        Assert.That(firstMove, Is.GreaterThanOrEqualTo(0), "mob started runaway");

        bool sawReverse = false;
        int shortHalts = 0;
        long? stoppedAt = null;
        for (int i = firstMove + 1; i < blocks.Count; i++) {
            bool mov = blocks[i].Velocity.LengthSquared() > 1;
            bool prevMov = blocks[i - 1].Velocity.LengthSquared() > 1;
            if (mov && prevMov && Vector3.Dot(blocks[i].Velocity, blocks[i - 1].Velocity) < 0) {
                sawReverse = true;
            }
            if (prevMov && !mov) {
                stoppedAt = blocks[i].Tick;
            } else if (!prevMov && mov && stoppedAt is { } st) {
                if (blocks[i].Tick - st < 250) {
                    shortHalts++;
                }
                stoppedAt = null;
            }
        }
        Assert.That(sawReverse, Is.True, "mob reversed from runaway into chase");
        Assert.That(shortHalts, Is.EqualTo(0), "runaway -> chase turnaround holds the short Attack_Idle_A stop");
    }

    [Test]
    public void Chase_CatchUpToStationaryTarget_EmitsStopWithinBattleInterval() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 260, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Rig, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_Stop.xml", [], [
                new TraceNode("trace", [
                    new StandbyNode("standby", [], 1000, 0, "", Vector3.Zero, 1, 0, 0, false),
                ], 4000, 0, "", 0, 200, 0, 0, false),
            ], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_Stop.xml"));
        test.Session.Player.Position = npc.Position + new Vector3(-450, 0, 0);

        // When the mob genuinely stops (1000 ms standby), the stop block still goes out within one battle interval.
        long? reachedTick = null;
        long? stopBlockTick = null;
        test.TakeSent();
        for (long t = 0; t < 4000; t += Step) {
            long tick = Field.FieldTick + Step;
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            bool wasWalking = npc.MovementState.State == ActorState.Walk;
            npc.Update(tick);
            if (wasWalking && npc.MovementState.State == ActorState.Idle && reachedTick == null) {
                reachedTick = tick;
            }
            foreach (WireBlock b in ParseControls(test.TakeSent(), tick, boss: false)) {
                if (reachedTick != null && b.Velocity.LengthSquared() <= 1 && stopBlockTick == null) {
                    stopBlockTick = tick;
                }
            }
            if (stopBlockTick != null) {
                break;
            }
        }
        Assert.That(reachedTick, Is.Not.Null, "mob reached stationary player");
        Assert.That(stopBlockTick, Is.Not.Null, "stop block went out");
        Assert.That(stopBlockTick!.Value - reachedTick!.Value, Is.LessThanOrEqualTo(NpcControlCadence.BattleIntervalMs + Step),
            "stop block goes out once the one-interval hold expires");
    }

    [Test]
    public void SkillCastDash_SingleStuckTick_DoesNotEmitVelZeroBlip() {
        var dashKeys = new Dictionary<string, (string Name, float Time)[]>(EndKeys) {
            ["Attack_01_A"] = [("move0", 0.05f), ("move1", 0.85f), ("end", 1.2f)],
        };
        StartCaster(Rig, dashKeys, Skill(50100020, 400f, ("Attack_01_A", "p0")));
        Cast(50100020);

        // Advance until the dash is actively moving.
        var blocks = new List<WireBlock>();
        for (int i = 0; i < 15; i++) {
            long tick = Field.FieldTick + Step;
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Update(tick);
            blocks.AddRange(ParseControls(test.TakeSent(), tick, boss: false));
            if (npc.MovementState.Velocity.LengthSquared() > 100) {
                break;
            }
        }
        Assert.That(npc.MovementState.Velocity.LengthSquared(), Is.GreaterThan(100), "dash is moving");

        // Simulate one low-delta tick (e.g. navmesh seam) by setting lastPosition to the post-move spot:
        // MoveStraight advances on the tick, so instead directly test MovementState.UpdateControl with identical positions.
        var lastPosField = typeof(MovementState).GetField("lastPosition", Any)!;
        var updateControl = typeof(MovementState).GetMethod("UpdateControl", Any)!;
        var velProp = typeof(MovementState).GetProperty(nameof(MovementState.Velocity), Any)!;
        Vector3 dashVel = npc.MovementState.Velocity;

        // Tick 1 stuck: velocity must NOT zero out yet.
        lastPosField.SetValue(npc.MovementState, npc.Position);
        velProp.SetValue(npc.MovementState, dashVel);
        updateControl.Invoke(npc.MovementState, [(long) Step]);
        Assert.That(npc.MovementState.Velocity.LengthSquared(), Is.GreaterThan(100), "single stuck tick does not zero dash velocity");

        // Tick 2 consecutively stuck: now velocity zeroes out.
        lastPosField.SetValue(npc.MovementState, npc.Position);
        velProp.SetValue(npc.MovementState, dashVel);
        updateControl.Invoke(npc.MovementState, [(long) Step]);
        Assert.That(npc.MovementState.Velocity, Is.EqualTo(Vector3.Zero), "two consecutive stuck ticks report stopped");
    }

    [Test]
    public void SkillCast_SendsStateZeroAndSequenceMinusOne() {
        var castKeys = new Dictionary<string, (string Name, float Time)[]>(EndKeys) {
            ["Attack_01_A"] = [("p0", 0.4f), ("end", 1.0f)],
        };
        StartCaster(Rig, castKeys, Skill(50100021, ("Attack_01_A", "p0")));
        Cast(50100021);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.PcSkill));

        List<WireBlock> blocks = Tick(800);
        Assert.That(blocks, Is.Not.Empty, "cast emitted NpcControl blocks");
        Assert.That(blocks, Has.All.Matches<WireBlock>(b => b.State == (byte) ActorState.None && b.Sequence == -1),
            "all NpcControl blocks during PcSkill send state 0 and seq -1");
    }

    [Test]
    public void MoveTo_FinalMovingBlock_ClampsVelocityToRemainingDistance() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Rig, EndKeys);
        EndBattle();
        npc.AiOff = true;
        Tick(100); // leave Spawn -> Idle

        // Walk 100 units at 100 u/s (400 ms cadence => 40 units/interval, 2.5 intervals => final block has ~20 units left => ~50 u/s).
        npc.MovementState.TryMoveTo(npc.Position + new Vector3(100, 0, 0), isBattle: false, sequence: "Walk_A");
        List<WireBlock> blocks = Tick(1800);

        List<WireBlock> moving = blocks.Where(b => b.Velocity.LengthSquared() > 1).ToList();
        Assert.That(moving.Count, Is.GreaterThanOrEqualTo(2), "walk emitted mid and final moving blocks");
        float firstSpeed = moving[0].Velocity.Length();
        float finalSpeed = moving[^1].Velocity.Length();
        Assert.That(firstSpeed, Is.EqualTo(100f).Within(2f), "mid-stretch keeps full walk speed");
        Assert.That(finalSpeed, Is.LessThan(80f).And.GreaterThan(10f), "final moving block clamps velocity to remaining distance / interval");
    }

    [Test]
    public void Patrol_CornerWithoutArrive_KeepsFullSpeed() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Rig, EndKeys);
        EndBattle();
        npc.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_Corner", false, 1, true, [
            new MS2WayPoint("w1", true, npc.Position + new Vector3(100, 0, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w2", true, npc.Position + new Vector3(100, 300, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w3", true, npc.Position + new Vector3(0, 300, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w4", true, npc.Position, Vector3.Zero, "", "", 0, false),
        ]));

        List<WireBlock> blocks = Tick(4000);
        List<WireBlock> moving = blocks.Where(b => b.Velocity.LengthSquared() > 1).ToList();
        Assert.That(moving.Count, Is.GreaterThanOrEqualTo(4));
        Assert.That(moving.Select(b => b.Velocity.Length()), Has.All.GreaterThan(95f),
            "patrol corners without arrive animations do not slow down");
    }

    [Test]
    public void Boss_IdleAndPatrol_SendsAt200MsCadence() {
        NpcMetadata meta = AiStateTests.Npc(CasterId);
        CasterMetadata = meta with {
            Basic = meta.Basic with { Friendly = 0, Class = 3 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Rig, EndKeys);
        EndBattle();
        npc.AiOff = true;
        Tick(500); // settle into Idle

        List<WireBlock> idleBlocks = Tick(4000, boss: true);
        double idleRate = idleBlocks.Count / 4.0;
        Assert.That(idleRate, Is.InRange(4.2, 5.5), "boss idle sends at ~200 ms cadence");

        npc.MovementState.TryMoveTo(npc.Position + new Vector3(600, 0, 0), isBattle: false, sequence: "Walk_A");
        List<WireBlock> walkBlocks = Tick(4000, boss: true);
        double walkRate = walkBlocks.Count / 4.0;
        Assert.That(walkRate, Is.InRange(4.2, 5.8), "boss patrol walk sends at ~200 ms cadence");
    }

    [Test]
    public void FriendlyNpc_MovingSendsAt300Ms_IdleAt400Ms() {
        NpcMetadata meta = AiStateTests.Npc(CasterId);
        CasterMetadata = meta with {
            Basic = meta.Basic with { Friendly = 1, Class = 0 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Rig, EndKeys);
        EndBattle();
        npc.AiOff = true;
        Tick(500); // settle into Idle

        List<WireBlock> idleBlocks = Tick(6000);
        double idleRate = idleBlocks.Count / 6.0;
        Assert.That(idleRate, Is.InRange(2.1, 2.8), "friendly stationary stays at ~400 ms cadence");

        npc.MovementState.TryMoveTo(npc.Position + new Vector3(800, 0, 0), isBattle: false, sequence: "Walk_A");
        List<WireBlock> walkBlocks = Tick(6000);
        double walkRate = walkBlocks.Count / 6.0;
        Assert.That(walkRate, Is.InRange(3.0, 3.8), "friendly moving sends at ~300 ms cadence");
    }

    [Test]
    public void DeadNpc_HeartbeatsStateZeroSeqMinusOneEvery200Ms_SkipsEmptyField() {
        StartCaster(Rig, EndKeys);
        var property = (SkillMetadataProperty) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(1, 1, null, property, null!, null!);
        SkillMetadataAttack attack = Attack("p0") with {
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 1_000_000,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        npc.ApplyDamage(test.Session.Player, new DamageRecord(skill, attack), attack);
        Tick(30);
        Assert.That(npc.IsDead, Is.True);

        List<WireBlock> blocks = Tick(1000);
        Assert.That(blocks.Count, Is.InRange(4, 6), "5 heartbeats/s while dead");
        Assert.That(blocks, Has.All.Matches<WireBlock>(b => b.Flags == 0 && b.State == 0 && b.Sequence == -1 && b.Velocity == Vector3.Zero));

        // Empty field skips broadcast cheaply without bumping serial.
        short serialBefore = npc.SequenceCounter;
        Field.Players.Clear();
        Tick(600);
        Assert.That(npc.SequenceCounter, Is.EqualTo(serialBefore), "empty field skips dead heartbeat broadcast");
    }

    [Test]
    public void Standby_LookTo_SendsControlOnNextUpdate() {
        StartCaster(Rig, EndKeys);
        EndBattle();
        npc.AiOff = true;
        Tick(500); // settle into Idle and send an initial block
        // Advance just past a fresh send so the periodic timer is near 0.
        List<WireBlock> wait = [];
        for (int i = 0; i < 30 && wait.Count == 0; i++) {
            wait = Tick(Step);
        }
        Assert.That(wait, Is.Not.Empty);

        // Turn 90 degrees while standing via Transform.LookTo (bypassing Rotation setter).
        Vector3 turned = new(-npc.Transform.FrontAxis.Y, npc.Transform.FrontAxis.X, 0);
        npc.Transform.LookTo(Vector3.Normalize(turned));

        List<WireBlock> next = Tick(Step);
        Assert.That(next.Count, Is.EqualTo(1), "standing facing change goes out on the next update, not after 400 ms");
    }

    [Test]
    public void Standing_BlockedDashOnFirstTick_DoesNotEmitFakeMovingBlock() {
        StartCaster(Rig, EndKeys);
        EndBattle();
        npc.AiOff = true;
        Tick(500); // settle into Idle with SentMoving == false

        var lastPosField = typeof(MovementState).GetField("lastPosition", Any)!;
        var updateControl = typeof(MovementState).GetMethod("UpdateControl", Any)!;
        var velProp = typeof(MovementState).GetProperty(nameof(MovementState.Velocity), Any)!;

        // Simulate starting a dash while pinned against a wall (actor did not move on tick 1).
        lastPosField.SetValue(npc.MovementState, npc.Position);
        velProp.SetValue(npc.MovementState, new Vector3(500, 0, 0));
        npc.SendControl = false;
        updateControl.Invoke(npc.MovementState, [(long) Step]);

        Assert.That(npc.MovementState.Velocity, Is.EqualTo(Vector3.Zero),
            "a standing npc blocked on tick 1 must not emit a fake moving block into the wall");
    }

    [Test]
    public void Patrol_NonPatrolMoveTo_ClampsFinalVelocity() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Rig, EndKeys);
        EndBattle();
        npc.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_LoopNoArrive", false, 1, true, [
            new MS2WayPoint("w1", true, npc.Position + new Vector3(200, 0, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w2", true, npc.Position + new Vector3(200, 200, 0), Vector3.Zero, "", "", 0, false),
        ]));
        Tick(200); // start patrolling so Patrol + WaypointBefore are active

        // Now interrupt with a non-patrol MoveTo (e.g., AI MoveNode or return walk) that stops at its goal.
        npc.AiOff = true;
        npc.MovementState.TryMoveTo(npc.Position + new Vector3(100, 0, 0), isBattle: false, sequence: "Walk_A");
        List<WireBlock> blocks = Tick(1800);

        List<WireBlock> moving = blocks.Where(b => b.Velocity.LengthSquared() > 1).ToList();
        Assert.That(moving.Count, Is.GreaterThanOrEqualTo(2), "walk emitted mid and final moving blocks");
        Assert.That(moving[0].Velocity.Length(), Is.EqualTo(100f).Within(2f), "mid-stretch keeps full walk speed");
        Assert.That(moving[^1].Velocity.Length(), Is.LessThan(80f).And.GreaterThan(10f),
            "non-patrol MoveTo on a patrolling npc still clamps its final moving block");
    }

    [Test]
    public void WorldPath_RemainingPathDistance_SumsSegmentsAroundCorners() {
        StartCaster(Rig, EndKeys);
        EndBattle();
        npc.AiOff = true;

        // L-shaped world path (100u east, then 100u north): straight-line distance is ~141.4u, path length is 200u.
        Vector3 p0 = npc.Position;
        Vector3 p1 = p0 + new Vector3(100, 0, 0);
        Vector3 p2 = p1 + new Vector3(0, 100, 0);
        Assert.That(npc.Navigation!.SetWorldPath([p0, p1, p2]), Is.True);

        // Advance 20u along the first leg -> segmentEnd = p0 + (20,0,0); remaining = 80 + 100 = 180u.
        (_, Vector3 segmentEnd) = npc.Navigation.Advance(TimeSpan.FromSeconds(0.2), 100f, out bool followSegment);
        Assert.That(followSegment, Is.True);
        float? remaining = npc.Navigation.RemainingPathDistance(p0, segmentEnd, maxDistance: 500f);
        Assert.That(remaining, Is.Not.Null, "world path reports path distance rather than null");
        Assert.That(remaining!.Value, Is.EqualTo(200f).Within(1f), "sums current segment and remaining legs around corner");
    }
}
