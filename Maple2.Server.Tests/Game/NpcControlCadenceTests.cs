using System;
using System.Collections.Generic;
using System.Numerics;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Model.Enum;

namespace Maple2.Server.Tests.Game;

// When an npc's control block goes out. Out of battle an npc is sent about every 0.4 s, in battle (and while
// spawning or casting) about every 0.2 s, while a player talks to it about every 0.1 s. A block goes out at once
// when the npc starts or stops moving, turns or changes speed while moving, is moved off the line the client draws
// (knockback, warp), changes state (stun, hit end, spawn end), or starts a skill. The client draws an npc on a straight line from the last block
// (position + velocity * time), so anything else can wait for the next periodic block. In an AI jump the client flies
// the arc itself, so only the period applies until the npc lands.
public class NpcControlCadenceTests {
    private const long TickMs = 15;
    private const float RunSpeed = 150f;

    private sealed class SimNpc {
        public readonly NpcControlCadence Cadence = new();
        public readonly List<long> Sends = [];
        public long Tick = 1_000_000;
        public Vector3 Position;
        public Vector3 Velocity;
        public Vector3 Facing = Vector3.UnitX;
        public ActorState State = ActorState.Idle;
        public float Speed = RunSpeed;
        public object? Skill;
        public bool InBattle;
        public bool Talking;
        public bool Jumping;
        public bool IsBoss;
        public bool IsFriendly;

        // The client's picture: the last block's position moved on by its velocity.
        private Vector3 sentPosition;
        private Vector3 sentVelocity;
        private long sentTick;
        public float MaxDrawnError;
        public float MaxHeightError;

        public bool Step() {
            var frame = new NpcControlFrame(Tick, Position, Velocity, Facing, State, Speed, Skill, InBattle, Talking, Jumping, IsBoss, IsFriendly);
            bool due = Cadence.Due(frame);
            if (due) {
                Sends.Add(Tick);
                Cadence.Sent(Tick, Position, Velocity, Skill, State, Facing);
                sentPosition = Position;
                sentVelocity = Velocity;
                sentTick = Tick;
            }
            Vector3 drawn = sentPosition + sentVelocity * ((Tick - sentTick) / 1000f);
            MaxDrawnError = Math.Max(MaxDrawnError, Vector3.Distance(drawn, Position));
            MaxHeightError = Math.Max(MaxHeightError, Math.Abs(drawn.Z - Position.Z));
            Tick += TickMs;
            return due;
        }

        public void Hold(double seconds) {
            Velocity = Vector3.Zero;
            for (long t = 0; t < seconds * 1000; t += TickMs) {
                Step();
            }
        }

        // Walks the path the way the server's walk does: 0.15 s segments, a straight line inside each.
        public void Walk(IReadOnlyList<Vector3> path) {
            State = ActorState.Walk;
            float dt = TickMs / 1000f;
            foreach (Vector3 end in path) {
                while (true) {
                    Vector3 offset = end - Position;
                    float distance = offset.Length();
                    if (distance < 1e-3f) {
                        break;
                    }
                    Vector3 direction = offset / distance;
                    float step = Math.Min(Speed * dt, distance);
                    Velocity = Speed * direction;
                    Facing = Vector3.Normalize(direction with { Z = 0 });
                    Position += step * direction;
                    Step();
                }
            }
            Velocity = Vector3.Zero;
            State = ActorState.Idle;
        }

        public double PerSecond(long fromTick, long toTick) {
            int count = Sends.FindAll(t => t >= fromTick && t < toTick).Count;
            return count / ((toTick - fromTick) / 1000.0);
        }
    }

    private static List<Vector3> Straight(Vector3 from, Vector3 direction, double seconds) {
        var path = new List<Vector3>();
        float segment = RunSpeed * 0.15f;
        int count = (int) (seconds / 0.15);
        for (int i = 1; i <= count; i++) {
            path.Add(from + direction * segment * i);
        }
        return path;
    }

    private static double SteadyRate(SimNpc npc, Action run) {
        npc.Step(); // first block
        long start = npc.Tick;
        run();
        double rate = npc.PerSecond(start, npc.Tick);
        TestContext.Out.WriteLine($"blocks/s {rate:0.00}, max drawn error {npc.MaxDrawnError:0.0}, height {npc.MaxHeightError:0.0}");
        return rate;
    }

    [Test]
    public void IdleNpc_AboutEvery400Ms() {
        var npc = new SimNpc();
        double rate = SteadyRate(npc, () => npc.Hold(20));
        Assert.That(rate, Is.InRange(2.2, 2.8));
    }

    [Test]
    public void WalkingStraight_AboutEvery400Ms_NotEveryTick() {
        var npc = new SimNpc();
        double rate = SteadyRate(npc, () => npc.Walk(Straight(npc.Position, Vector3.UnitX, 20)));
        Assert.That(rate, Is.InRange(2.2, 2.9));
        Assert.That(npc.MaxDrawnError, Is.LessThan(1f));
    }

    [Test]
    public void InBattle_AboutEvery200Ms_IdleAndChasing() {
        var npc = new SimNpc { InBattle = true };
        double idle = SteadyRate(npc, () => npc.Hold(10));
        Assert.That(idle, Is.InRange(4.5, 5.5));

        long start = npc.Tick;
        npc.Walk(Straight(npc.Position, Vector3.UnitY, 10));
        Assert.That(npc.PerSecond(start + 100, npc.Tick), Is.InRange(4.5, 5.6));
    }

    [TestCase(ActorState.Spawn)]
    [TestCase(ActorState.Regen)]
    [TestCase(ActorState.PcSkill)]
    public void SpawningOrCasting_AboutEvery200Ms(ActorState state) {
        var npc = new SimNpc { State = state };
        double rate = SteadyRate(npc, () => npc.Hold(10));
        Assert.That(rate, Is.InRange(4.5, 5.5));
    }

    [Test]
    public void Talking_AboutEvery100Ms() {
        var npc = new SimNpc { Talking = true };
        double rate = SteadyRate(npc, () => npc.Hold(10));
        Assert.That(rate, Is.InRange(9.0, 10.5));
    }

    [Test]
    public void StartAndStop_SentOnTheTick() {
        var npc = new SimNpc();
        npc.Hold(1);
        npc.Velocity = RunSpeed * Vector3.UnitX;
        npc.Position += npc.Velocity * (TickMs / 1000f);
        npc.State = ActorState.Walk;
        Assert.That(npc.Step(), Is.True, "start moving");
        for (int i = 0; i < 10; i++) {
            npc.Position += npc.Velocity * (TickMs / 1000f);
            npc.Step();
        }
        npc.Velocity = Vector3.Zero;
        npc.State = ActorState.Idle;
        Assert.That(npc.Step(), Is.True, "stop");
    }

    [Test]
    public void TurnWhileMoving_SentOnTheTick() {
        var npc = new SimNpc();
        npc.Step();
        npc.State = ActorState.Walk;
        npc.Velocity = RunSpeed * Vector3.UnitX;
        for (int i = 0; i < 5; i++) {
            npc.Position += npc.Velocity * (TickMs / 1000f);
            npc.Step();
        }
        npc.Velocity = RunSpeed * Vector3.UnitY;
        npc.Position += npc.Velocity * (TickMs / 1000f);
        Assert.That(npc.Step(), Is.True);
    }

    [Test]
    public void SpeedChangeWhileMoving_SentOnTheTick() {
        var npc = new SimNpc();
        npc.Step();
        npc.Velocity = RunSpeed * Vector3.UnitX;
        npc.State = ActorState.Walk;
        npc.Position += npc.Velocity * (TickMs / 1000f);
        npc.Step();
        npc.Velocity = 0.5f * RunSpeed * Vector3.UnitX;
        npc.Speed = 0.5f * RunSpeed;
        npc.Position += npc.Velocity * (TickMs / 1000f);
        Assert.That(npc.Step(), Is.True);
    }

    [Test]
    public void KnockedBackOrWarped_SentOnTheTick() {
        var npc = new SimNpc();
        npc.Hold(1);
        npc.Position += new Vector3(-60, 0, 0);
        Assert.That(npc.Step(), Is.True);
    }

    [Test]
    public void SkillStart_SentOnTheTick() {
        var npc = new SimNpc { InBattle = true };
        npc.Hold(1);
        npc.Skill = new object();
        npc.State = ActorState.PcSkill;
        Assert.That(npc.Step(), Is.True);
    }

    [Test]
    public void StandingStill_TurnSentOnTheTick_BattleChangeWaitsForPeriod() {
        var npc = new SimNpc();
        npc.Step();
        npc.Step();
        // A tiny jitter (under 5 degrees) waits for the periodic block.
        npc.Facing = Vector3.Normalize(new Vector3(1, 0.03f, 0));
        Assert.That(npc.Step(), Is.False, "tiny facing jitter waits");
        // A real turn while standing goes out on the tick.
        npc.Facing = Vector3.UnitY;
        Assert.That(npc.Step(), Is.True, "turn on the spot goes out promptly");
        Assert.That(npc.Step(), Is.False, "once");
        npc.InBattle = true;
        Assert.That(npc.Step(), Is.False, "battle on waits for ControlFlags");
    }

    [Test]
    public void Boss_IdleAndPatrol_AboutEvery200Ms() {
        var npc = new SimNpc { IsBoss = true };
        double idle = SteadyRate(npc, () => npc.Hold(10));
        Assert.That(idle, Is.InRange(4.5, 5.5));

        long start = npc.Tick;
        npc.Walk(Straight(npc.Position, Vector3.UnitX, 10));
        Assert.That(npc.PerSecond(start + 100, npc.Tick), Is.InRange(4.5, 5.6));
    }

    [Test]
    public void FriendlyNpc_MovingEvery300Ms_IdleEvery400Ms() {
        var npc = new SimNpc { IsFriendly = true };
        double idle = SteadyRate(npc, () => npc.Hold(20));
        Assert.That(idle, Is.InRange(2.2, 2.8));

        long start = npc.Tick;
        npc.Walk(Straight(npc.Position, Vector3.UnitX, 20));
        Assert.That(npc.PerSecond(start + 100, npc.Tick), Is.InRange(3.0, 3.7));
    }

    [Test]
    public void ClampArrivalVelocity_ScalesWhenWithinOneInterval() {
        var vel = new Vector3(100, 0, 0);
        // More than one interval (40 units) away: unchanged.
        Assert.That(NpcControlCadence.ClampArrivalVelocity(vel, 60f, 400), Is.EqualTo(vel));
        // Half an interval (20 units) away: clamped to 50 u/s.
        Assert.That(NpcControlCadence.ClampArrivalVelocity(vel, 20f, 400).X, Is.EqualTo(50f).Within(0.01f));
        // Very close (0.2 units): floored so Vector3S does not round to zero while moving.
        Assert.That(NpcControlCadence.ClampArrivalVelocity(vel, 0.2f, 400).X, Is.EqualTo(2f).Within(0.01f));
    }

    // A stun on a standing npc changes neither its velocity nor its position, nor (with no hit reaction) does it send
    // a hit entry: only the state tells the client.
    [TestCase(ActorState.Idle, ActorState.Stun)]
    [TestCase(ActorState.Stun, ActorState.Idle)]
    [TestCase(ActorState.Hit, ActorState.Idle)]
    [TestCase(ActorState.Regen, ActorState.Idle)]
    [TestCase(ActorState.Idle, ActorState.SummonRevive)]
    [TestCase(ActorState.Idle, ActorState.Emotion)]
    public void StandingStill_StateChange_SentOnTheTick(ActorState from, ActorState to) {
        var npc = new SimNpc { State = from, InBattle = true };
        npc.Hold(1);
        npc.Step();
        npc.State = to;
        Assert.That(npc.Step(), Is.True);
        Assert.That(npc.Step(), Is.False, "once");
    }

    [Test]
    public void PathWithCornersAndStops_DrawnLineStaysOnThePath() {
        var npc = new SimNpc();
        npc.Step();
        long start = npc.Tick;
        for (int lap = 0; lap < 5; lap++) {
            var path = new List<Vector3>();
            path.AddRange(Straight(npc.Position, Vector3.UnitX, 1.2));
            path.AddRange(Straight(path[^1], Vector3.Normalize(new Vector3(1, 1, 0)), 0.9));
            path.AddRange(Straight(path[^1], -Vector3.UnitY, 1.5));
            npc.Walk(path);
            npc.Hold(1.0);
        }
        TestContext.Out.WriteLine($"blocks/s {npc.PerSecond(start, npc.Tick):0.00}, max drawn error {npc.MaxDrawnError:0.0}, height {npc.MaxHeightError:0.0}");
        Assert.That(npc.MaxDrawnError, Is.LessThan(13f));
        Assert.That(npc.PerSecond(start, npc.Tick), Is.LessThan(4.0));
    }

    [Test]
    public void WalkingOverUnevenFloor_FewBlocks_DrawnLineClose() {
        // Floor points rise and fall from segment to segment, so the velocity tilts every 0.15 s.
        var npc = new SimNpc();
        npc.Step();
        long start = npc.Tick;
        var path = new List<Vector3>();
        float segment = RunSpeed * 0.15f;
        for (int i = 1; i <= 120; i++) {
            float x = segment * i;
            path.Add(new Vector3(x, 0, 30f * MathF.Sin(x / 300f) + (i % 3 == 0 ? 2f : 0f)));
        }
        npc.Walk(path);
        TestContext.Out.WriteLine($"blocks/s {npc.PerSecond(start, npc.Tick):0.00}, max drawn error {npc.MaxDrawnError:0.0}, height {npc.MaxHeightError:0.0}");
        Assert.That(npc.PerSecond(start, npc.Tick), Is.LessThan(5.0));
        Assert.That(npc.MaxDrawnError, Is.LessThan(13f));
        Assert.That(npc.MaxHeightError, Is.LessThan(6f));
    }

    [Test]
    public void AiJump_OnlyThePeriodInTheAir() {
        var npc = new SimNpc { InBattle = true };
        npc.Hold(1);
        long start = npc.Tick;
        npc.Jumping = true;
        Vector3 from = npc.Position;
        Vector3 to = from + new Vector3(600, 0, 150);
        for (int i = 1; i <= 80; i++) {
            float t = i / 80f;
            npc.Position = Vector3.Lerp(from, to, t) + new Vector3(0, 0, 300 * t * (1 - t));
            npc.Step();
        }
        double rate = npc.PerSecond(start, npc.Tick);
        // The arc leaves the last block's line by far more than the drift limit on every tick.
        Assert.That(rate, Is.InRange(4.0, 5.6));
    }

    [Test]
    public void SlowWalker_KeepsItsVelocity() {
        // 50 units per second on a diagonal moves under one unit per axis in a tick.
        Vector3 velocity = 50f * Vector3.Normalize(new Vector3(1, 1, 0));
        Vector3 previous = new(100, 100, 0);
        Vector3 position = previous + velocity * (TickMs / 1000f);
        Assert.That(NpcControlCadence.ReportedVelocity(velocity, position, previous, TickMs), Is.EqualTo(velocity));
        // Did not get anywhere: reported as standing.
        Assert.That(NpcControlCadence.ReportedVelocity(velocity, previous, previous, TickMs), Is.EqualTo(Vector3.Zero));
    }
}
