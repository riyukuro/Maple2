using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Tests.Game;

// A summoned pet's idle step (FieldPet.NextFollowTask) with its owner at 0 (trace 300, warp 3000): it stays near the
// owner, walks to one past its trace, and is put next to one past its warp with the summon sound (ResponsePet 2) sent to
// the owner. A wild pet stands. A trap that tames (forced, or with the gauge full) catches the pet; one short of a full
// gauge does not. The ids are made up.
[NonParallelizable]
public class PetIdleStepTests : NpcCastFixture {
    private FieldPet pet = null!;

    [TearDown]
    public void DisposePet() => pet?.Dispose();

    private FieldPet Pet(bool owned, Vector3 at) {
        StartCaster(["Idle_A"]);
        Assert.That(Field.NpcMetadata.TryGet(CasterId, out NpcMetadata? metadata), Is.True);
        var petMetadata = (PetMetadata) RuntimeHelpers.GetUninitializedObject(typeof(PetMetadata)) with {
            Id = CasterId, NpcId = CasterId, Type = 0, Distance = new PetMetadataDistance(3000, 300, 5000), Effect = [],
        };
        pet = new FieldPet(Field, 950, Field.Navigation.AddAgent(metadata!, at), new Npc(metadata!, null),
            new Item(TestGameSession.Metadata(61100010, type: 11, slotMax: 1)), petMetadata, string.Empty, owned ? test.Session.Player : null) {
            Position = at, Origin = at,
        };
        Field.Pets[pet.ObjectId] = pet;
        test.Session.Player.Position = Vector3.Zero;
        test.TakeSent();
        return pet;
    }

    private bool WarpSoundSent() => test.TakeSent().Any(packet => TestGameSession.Op(packet) == SendOp.ResponsePet && packet[2] == PetPacket.WarpSound(0).ToArray()[2]);

    [Test]
    public void APetNearItsOwner_Stays() {
        Pet(owned: true, new Vector3(200, 0, 0));
        var task = pet.NextFollowTask();
        Assert.Multiple(() => {
            Assert.That(task, Is.Not.Null);
            Assert.That(pet.Position, Is.EqualTo(new Vector3(200, 0, 0)));
            Assert.That(WarpSoundSent(), Is.False);
        });
    }

    [Test]
    public void APetPastItsTrace_WalksToItsOwner() {
        Pet(owned: true, new Vector3(900, 0, 0));
        var task = pet.NextFollowTask();
        Assert.Multiple(() => {
            Assert.That(task, Is.Not.Null);
            Assert.That(pet.Position, Is.EqualTo(new Vector3(900, 0, 0)), "it walks, it is not put there");
            Assert.That(WarpSoundSent(), Is.False);
        });
    }

    [Test]
    public void APetPastItsWarp_IsPutNextToItsOwner() {
        Pet(owned: true, new Vector3(4000, 0, 0));
        pet.NextFollowTask();
        Assert.Multiple(() => {
            Assert.That(Vector2.Distance(new Vector2(pet.Position.X, pet.Position.Y), Vector2.Zero), Is.LessThan(300));
            Assert.That(WarpSoundSent(), Is.True);
        });
    }

    [Test]
    public void AWildPet_Stands() {
        Pet(owned: false, new Vector3(4000, 0, 0));
        Assert.That(pet.NextFollowTask(), Is.Not.Null);
        Assert.That(pet.Position, Is.EqualTo(new Vector3(4000, 0, 0)));
    }

    // A trap (trap level 1) catches a wild pet when it is forced or fills the gauge; a trap short of a full gauge does
    // not. The caught pet dies on the spot.
    [TestCase(true, 1000, true)]
    [TestCase(false, 20000, true)]
    [TestCase(false, 1000, false)]
    public void ATrap_CatchesWhenForcedOrTheGaugeIsFull(bool forced, int points, bool caught) {
        Pet(owned: false, new Vector3(900, 0, 0));
        test.Register(TestGameSession.Metadata(61100010, type: 11, slotMax: 1));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { TamingPetMaxPoint = 10000 });
        test.SetTable(new CommonExpTable(new System.Collections.Generic.Dictionary<ExpType, CommonExpTable.Entry>()));
        test.SetTable(new MasteryRewardTable(new System.Collections.Generic.Dictionary<MasteryType, System.Collections.Generic.IReadOnlyDictionary<int, MasteryRewardTable.Entry>>()));
        var skill = new SkillMetadata(1, 1, null, (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)), null!, null!);
        var trap = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Pet = new SkillMetadataPet(TamingGroup: 0, TrapLevel: 1, TamingPoint: points, ForcedTaming: forced),
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        test.TakeSent();
        pet.ApplyDamage(test.Session.Player, new DamageRecord(skill, trap), trap);
        Assert.Multiple(() => {
            Assert.That(pet.IsDead, Is.EqualTo(caught));
            Assert.That(test.TakeSent().Any(packet => TestGameSession.Op(packet) == SendOp.FieldAddItem), Is.EqualTo(caught), "the caught pet dropped to its catcher");
        });
    }

    private const int StepMs = 15;
    private static readonly string[] PetSequences = ["Idle_A", "Walk_A", "Run_A", "Bore_A"];
    private static readonly Dictionary<string, (string Name, float Time)[]> PetEndKeys =
        PetSequences.ToDictionary(name => name, _ => new[] { ("end", 1f) });

    private FieldPet AnimatedPet(Vector3 at, Vector3 ownerAt, NpcAction[] actions, float trace = 300, float warp = 3000) {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> {
                [BasicAttribute.Health] = 2500,
                [BasicAttribute.MovementSpeed] = 150,
            }, [], [], [], []),
            Action = new NpcMetadataAction(0, 50, 150, actions, 150, ""),
        };
        StartCaster(PetSequences, PetEndKeys);
        Assert.That(Field.NpcMetadata.TryGet(CasterId, out NpcMetadata? metadata), Is.True);
        var petMetadata = (PetMetadata) RuntimeHelpers.GetUninitializedObject(typeof(PetMetadata)) with {
            Id = CasterId, NpcId = CasterId, Type = 0, Distance = new PetMetadataDistance(warp, trace, 5000), Effect = [],
        };
        AnimationMetadata? animation = Field.NpcMetadata.GetAnimation(metadata!.Model.Name);
        pet = new FieldPet(Field, 950, Field.Navigation.AddAgent(metadata!, at), new Npc(metadata!, animation),
            new Item(TestGameSession.Metadata(61100010, type: 11, slotMax: 1)), petMetadata, string.Empty, test.Session.Player) {
            Position = at, Origin = at,
        };
        Field.Pets[pet.ObjectId] = pet;
        test.Session.Player.Position = ownerAt;
        // Finish spawn state so the pet is idle on the navmesh.
        pet.MovementState.Update(Field.FieldTick);
        test.TakeSent();
        return pet;
    }

    private void StepPet(long ms, Vector3 ownerStepPerTick, List<(float Speed, string Seq, float DistToOwner)>? trace = null) {
        for (long t = 0; t < ms; t += StepMs) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + StepMs);
            test.Session.Player.Position += ownerStepPerTick;
            pet.Update(Field.FieldTick);
            trace?.Add((
                new Vector2(pet.MovementState.Velocity.X, pet.MovementState.Velocity.Y).Length(),
                pet.Animation.PlayingSequence?.Name ?? "",
                Vector2.Distance(new Vector2(pet.Position.X, pet.Position.Y), new Vector2(test.Session.Player.Position.X, test.Session.Player.Position.Y))
            ));
        }
    }

    // A summoned pet follows a running owner continuously via target-distance repath at ~525 u/s (original server p50
    // 524 u/s) instead of lagging at 225 u/s to a frozen snapshot of where the owner used to stand.
    [Test]
    public void MovingOwner_PetFollowsContinuouslyAtCatchUpSpeed() {
        AnimatedPet(at: new Vector3(-1800, 0, 0), ownerAt: new Vector3(-1400, 0, 0), actions: [new NpcAction("Idle_A", 10000)]);
        var samples = new List<(float Speed, string Seq, float DistToOwner)>();

        // Owner runs 1600u east at 400 u/s for 4 s (from -1400 to +200, inside FlatNavigation [-2000..+2000]), then stops 1.5 s.
        StepPet(4000, new Vector3(400f * StepMs / 1000f, 0, 0), samples);
        StepPet(1500, Vector3.Zero, samples);

        float maxRunSpeed = samples.Where(s => s.Seq == "Run_A").Select(s => s.Speed).DefaultIfEmpty(0f).Max();
        float minDist = samples.Min(s => s.DistToOwner);
        float finalDist = samples[^1].DistToOwner;
        Assert.Multiple(() => {
            Assert.That(maxRunSpeed, Is.InRange(500f, 560f), "pet run-follow matches original server ~525 u/s");
            Assert.That(minDist, Is.LessThan(165f), "pet caught up to StopDistance while owner ran");
            Assert.That(finalDist, Is.LessThanOrEqualTo(300f), "pet ended within traceDistance of the owner");
            Assert.That(WarpSoundSent(), Is.False, "pet kept up without needing to warp");
        });
    }

    // Near a still owner the pet strolls with Walk_A at WalkSpeed * msp (75 u/s, original server p50 74.2 u/s) inside
    // MoveArea, and immediately switches to Run_A when the owner moves past traceDistance.
    [Test]
    public void StillOwner_PetStrollsWithWalkA_AndInterruptsToRunWhenOwnerLeaves() {
        AnimatedPet(at: Vector3.Zero, ownerAt: Vector3.Zero, actions: [new NpcAction("Walk_A", 10000)]);
        var strollSamples = new List<(float Speed, string Seq, float DistToOwner)>();

        StepPet(4000, Vector3.Zero, strollSamples);

        var walkSpeeds = strollSamples.Where(s => s.Seq == "Walk_A" && s.Speed > 1f).Select(s => s.Speed).ToList();
        Assert.That(walkSpeeds, Is.Not.Empty, "pet strolled with Walk_A near still owner");
        float maxStrollDist = strollSamples.Max(s => s.DistToOwner);
        Assert.Multiple(() => {
            Assert.That(walkSpeeds.Max(), Is.InRange(70f, 80f), "stroll speed is WalkSpeed * msp (~75 u/s)");
            Assert.That(maxStrollDist, Is.LessThanOrEqualTo(165f), "stroll stays inside MoveArea around owner");
        });

        // Owner suddenly moves 500u away: pet interrupts standby/stroll promptly and runs with Run_A at ~525 u/s.
        test.Session.Player.Position = new Vector3(500, 0, 0);
        var catchupSamples = new List<(float Speed, string Seq, float DistToOwner)>();
        StepPet(300, Vector3.Zero, catchupSamples);

        Assert.That(catchupSamples.Any(s => s.Seq == "Run_A" && s.Speed >= 500f), Is.True,
            "pet interrupted idle/stroll within 300 ms to run after owner at catch-up speed");
    }

    // Every stroll target picked by TryPickStrollTarget is far enough from the pet (> one SmoothPath step of 50 u)
    // that SmoothPath emits >= 2 points and the stroll moves at ~75 u/s instead of cancelling at 0 velocity.
    [Test]
    public void StillOwner_ConsecutiveStrollsAlwaysMoveAtWalkSpeed() {
        AnimatedPet(at: Vector3.Zero, ownerAt: Vector3.Zero, actions: [new NpcAction("Walk_A", 10000)]);
        Assert.That(Field.NpcMetadata.TryGet(CasterId, out NpcMetadata? metadata), Is.True);
        AnimationMetadata? animation = Field.NpcMetadata.GetAnimation(metadata!.Model.Name);
        var petMetadata = (PetMetadata) RuntimeHelpers.GetUninitializedObject(typeof(PetMetadata)) with {
            Id = CasterId, NpcId = CasterId, Type = 0, Distance = new PetMetadataDistance(3000, 300, 5000), Effect = [],
        };

        int movedRounds = 0;
        const int Rounds = 35;
        for (int round = 0; round < Rounds; round++) {
            pet.Dispose();
            Field.Pets.Clear();
            pet = new FieldPet(Field, 960 + round, Field.Navigation.AddAgent(metadata!, Vector3.Zero), new Npc(metadata!, animation),
                new Item(TestGameSession.Metadata(61100010, type: 11, slotMax: 1)), petMetadata, string.Empty, test.Session.Player) {
                Position = Vector3.Zero, Origin = Vector3.Zero,
            };
            Field.Pets[pet.ObjectId] = pet;
            test.Session.Player.Position = Vector3.Zero;
            pet.MovementState.Update(Field.FieldTick);

            var trace = new List<(float Speed, string Seq, float DistToOwner)>();
            StepPet(240, Vector3.Zero, trace);
            if (trace.Any(s => s.Seq == "Walk_A" && s.Speed is >= 70f and <= 80f)) {
                movedRounds++;
            }
        }

        Assert.That(movedRounds, Is.EqualTo(Rounds), "every stroll round moved at Walk_A ~75 u/s without a 0-velocity cancel");
    }

    // A trace = 200 pet whose owner stands diagonally off a navmesh corner (snapped corner > 200 u away, inside
    // NearestPolyExtents) respects the post-warp cooldown instead of looping WarpTo + WarpSound at ~19 Hz.
    [Test]
    public void OwnerOffNavmeshCorner_Trace200PetDoesNotWarpStorm() {
        AnimatedPet(at: new Vector3(1950, 1950, 0), ownerAt: new Vector3(2180, 2180, 0),
            actions: [new NpcAction("Idle_A", 10000)], trace: 200, warp: 1200);
        int warpSounds = 0;
        byte warpMode = PetPacket.WarpSound(0).ToArray()[2];
        test.TakeSent();

        for (long t = 0; t < 1000; t += StepMs) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + StepMs);
            pet.Update(Field.FieldTick);
            warpSounds += test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.ResponsePet && packet[2] == warpMode);
        }

        Assert.That(warpSounds, Is.InRange(1, 2), "post-warp cooldown prevents a WarpSound/PathTo storm near a navmesh corner");
    }

    // If battle cancels an active followWalk, exiting battle with the owner still reachable runs after them instead of
    // mistaking the battle cancellation for an unreachable follow path and warping.
    [Test]
    public void BattleExitWithOwnerAway_RunsInsteadOfSpuriousWarp() {
        AnimatedPet(at: new Vector3(-500, 0, 0), ownerAt: Vector3.Zero, actions: [new NpcAction("Idle_A", 10000)]);
        StepPet(120, Vector3.Zero);
        Assert.That(WarpSoundSent(), Is.False, "pet started running toward owner");

        pet.BattleState.ForceTarget(npc);
        StepPet(30, Vector3.Zero);

        pet.BattleState.CanBattle = false;
        typeof(Maple2.Server.Game.Model.ActorStateComponent.BattleState).GetField("target", Any)!.SetValue(pet.BattleState, null);
        test.Session.Player.Position = new Vector3(200, 0, 0);
        test.TakeSent();

        var trace = new List<(float Speed, string Seq, float DistToOwner)>();
        StepPet(500, Vector3.Zero, trace);

        Assert.Multiple(() => {
            Assert.That(WarpSoundSent(), Is.False, "battle-cancelled followWalk must not trigger a spurious warp");
            Assert.That(trace.Any(s => s.Seq == "Run_A" && s.Speed >= 500f), Is.True, "pet resumed running to its owner");
        });
    }

    // Walk_A -> Action.Walk calls HoldStop(), and if the owner teleports on the next tick WarpTo must release the stop
    // hold so NpcControl goes out on the same tick as PetPacket.WarpSound.
    [Test]
    public void WalkStrollInterruptThenTeleport_WarpSendsNpcControlOnSameTick() {
        AnimatedPet(at: Vector3.Zero, ownerAt: Vector3.Zero, actions: [new NpcAction("Walk_A", 10000)], trace: 300, warp: 1200);
        bool strollingSent = false;
        for (int i = 0; i < 30 && !strollingSent; i++) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + StepMs);
            pet.Update(Field.FieldTick);
            if (pet.Animation.PlayingSequence?.Name == "Walk_A" && pet.MovementState.Velocity.LengthSquared() > 1f
                && Sent(SendOp.NpcControl, out _) > 0) {
                strollingSent = true;
            }
        }
        Assert.That(strollingSent, Is.True, "pet emitted a moving Walk_A control block");

        // Trigger Walk_A -> Action.Walk interrupt (calls HoldStop).
        test.Session.Player.Position = new Vector3(450, 0, 0);
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + StepMs);
        pet.Update(Field.FieldTick);

        // Next tick: owner teleports past warpDistance.
        test.Session.Player.Position = new Vector3(1900, 0, 0);
        test.TakeSent();
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + StepMs);
        pet.Update(Field.FieldTick);

        List<byte[]> packets = test.TakeSent();
        byte warpMode = PetPacket.WarpSound(0).ToArray()[2];
        bool hasWarpSound = packets.Any(p => TestGameSession.Op(p) == SendOp.ResponsePet && p[2] == warpMode);
        bool hasNpcControl = packets.Any(p => TestGameSession.Op(p) == SendOp.NpcControl);
        Assert.Multiple(() => {
            Assert.That(hasWarpSound, Is.True, "warp sent WarpSound");
            Assert.That(hasNpcControl, Is.True, "warp released stop hold so NpcControl went out on the same tick");
        });
    }

    // A mid-follow warp in FieldPet.Update stands idle on the warp tick instead of falling through to a same-tick Walk_A stroll.
    [Test]
    public void MidFollowWarp_StandsOnWarpTickInsteadOfStrolling() {
        AnimatedPet(at: new Vector3(-1500, 0, 0), ownerAt: new Vector3(-1000, 0, 0),
            actions: [new NpcAction("Walk_A", 10000)], trace: 300, warp: 1200);
        StepPet(300, Vector3.Zero);
        Assert.That(WarpSoundSent(), Is.False, "pet starts by running, not warping");

        test.Session.Player.Position = new Vector3(1500, 0, 0);
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + StepMs);
        pet.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(WarpSoundSent(), Is.True, "pet warped immediately");
            Assert.That(pet.MovementState.State, Is.EqualTo(ActorState.Idle), "pet stands on the warp tick");
            Assert.That(pet.Animation.PlayingSequence?.Name, Is.EqualTo("Idle_A"), "pet does not fall through to Walk_A on the warp tick");
        });
    }

    // If the owner teleports past warpDistance while the pet is already mid-follow, the pet warps immediately.
    [Test]
    public void OwnerTeleportsMidFollow_PetWarpsImmediately() {
        AnimatedPet(at: new Vector3(-1500, 0, 0), ownerAt: new Vector3(-1000, 0, 0), actions: [new NpcAction("Idle_A", 10000)], warp: 1200);
        StepPet(300, Vector3.Zero);
        Assert.That(WarpSoundSent(), Is.False, "pet starts by running, not warping");

        test.Session.Player.Position = new Vector3(1500, 0, 0);
        StepPet(100, Vector3.Zero);

        Assert.Multiple(() => {
            Assert.That(WarpSoundSent(), Is.True, "pet warped immediately when owner teleported mid-follow");
            Assert.That(Vector2.Distance(new Vector2(pet.Position.X, pet.Position.Y), new Vector2(1500, 0)), Is.LessThan(300f));
        });
    }

    // When the owner mounts a fast mount (RunXSpeed 7.0 = 700 u/s), the pet scales its catch-up speed to ~700 u/s.
    [Test]
    public void MountedOwner_PetMatchesFastMountSpeed() {
        AnimatedPet(at: new Vector3(-1800, 0, 0), ownerAt: new Vector3(-1400, 0, 0), actions: [new NpcAction("Idle_A", 10000)]);
        var rideMeta = (RideMetadata) RuntimeHelpers.GetUninitializedObject(typeof(RideMetadata)) with {
            Id = 50600240,
            Basic = (RideMetadataBasic) RuntimeHelpers.GetUninitializedObject(typeof(RideMetadataBasic)),
            Speed = new RideMetadataSpeed(1f, 5.25f, 7.0f, 1f),
        };
        test.Session.Ride = new Maple2.Server.Game.Manager.RideManager(test.Session) {
            Ride = new Ride(test.Session.Player.ObjectId, rideMeta, new RideOnActionDefault(50600240, 1, new Item(TestGameSession.Metadata(50600240)))),
        };

        var samples = new List<(float Speed, string Seq, float DistToOwner)>();
        StepPet(2500, new Vector3(650f * StepMs / 1000f, 0, 0), samples);
        StepPet(1000, Vector3.Zero, samples);

        float maxRunSpeed = samples.Where(s => s.Seq == "Run_A").Select(s => s.Speed).DefaultIfEmpty(0f).Max();
        Assert.Multiple(() => {
            Assert.That(maxRunSpeed, Is.InRange(680f, 720f), "pet scales catch-up speed to mounted owner (~700 u/s)");
            Assert.That(samples[^1].DistToOwner, Is.LessThan(200f), "pet caught up with mounted owner");
            Assert.That(WarpSoundSent(), Is.False);
        });
    }
}
