using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// A wild pet that is fed (riyukuro/MS2Godot#259). The client draws it at twice its size, with the taming effects, while
// SyncPetTamingPoint (pet, tamer, points) names a tamer (petactor.cpp:346, :479). On the original server the first 1000
// point candy brought the pet to 3000; the points then fell by 100 a second to a sync of tamer 0 and points 0, which was
// also sent when the pet lost its target. The pet stands at 900, the feeder at 0.
[NonParallelizable]
public class WildPetTamingTests : NpcCastFixture {
    private const int PetObjectId = 950;
    private const int Candy = 1000;

    private FieldPet pet = null!;
    private int feeder;

    [TearDown]
    public void DisposePet() => pet?.Dispose();

    [SetUp]
    public void SpawnPet() {
        StartCaster(["Idle_A", "Run_A"]);
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { TamingPetMaxPoint = 10000, TamingPetValidDistance = 3000 });
        Assert.That(Field.NpcMetadata.TryGet(CasterId, out NpcMetadata? metadata), Is.True);
        var petMetadata = (PetMetadata) RuntimeHelpers.GetUninitializedObject(typeof(PetMetadata)) with {
            Id = CasterId, NpcId = CasterId, Distance = new PetMetadataDistance(3000, 300, 5000), Effect = [],
        };
        var at = new Vector3(900, 0, 0);
        metadata = metadata! with { Distance = new NpcMetadataDistance(100, 3000, 300, 0, 3000, 250, 80) };
        pet = new FieldPet(Field, PetObjectId, Field.Navigation.AddAgent(metadata, at), new Npc(metadata, null),
            new Item(TestGameSession.Metadata(61000002, type: 11, slotMax: 1)), petMetadata, string.Empty) { Position = at, Origin = at };
        Field.Pets[pet.ObjectId] = pet;
        feeder = test.Session.Player.ObjectId;
        test.TakeSent();
    }

    private void Feed(int points = Candy, IActor? caster = null) =>
        Hit(new SkillMetadataPet(TamingGroup: 0, TrapLevel: 0, TamingPoint: points, ForcedTaming: false), caster);

    // The snare that catches at once (94000006: 9000 points in its row).
    private void Snare() => Hit(new SkillMetadataPet(TamingGroup: 0, TrapLevel: 3, TamingPoint: 9000, ForcedTaming: true));

    private void Hit(SkillMetadataPet effect, IActor? caster = null) {
        var skill = new SkillMetadata(94000002, 1, null, (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)), null!, null!);
        var feed = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Pet = effect,
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        LastFeed = new DamageRecord(skill, feed);
        pet.ApplyDamage(caster ?? test.Session.Player, LastFeed, feed);
    }

    private DamageRecord LastFeed = null!;

    // The taming syncs the player got: (tamer, points).
    private static List<(int Tamer, int Point)> Syncs(TestGameSession session) => session.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.SyncPetTamingPoint)
        .Select(packet => {
            Assert.That(BitConverter.ToInt32(packet, 2), Is.EqualTo(PetObjectId));
            return (BitConverter.ToInt32(packet, 6), BitConverter.ToInt32(packet, 10));
        }).ToList();

    private void Run(int ms, int step = 50) {
        for (int t = 0; t < ms; t += step) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + step);
            pet.Update(Field.FieldTick);
        }
    }

    private TestGameSession Another(int objectId, float x) {
        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, objectId);
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(other.Session.Player, Field);
        other.Session.Field = Field;
        other.Session.Player.Position = new Vector3(x, 0, 0);
        Field.Players[objectId] = other.Session.Player;
        return other;
    }

    [Test]
    public void TheFirstCandy_BringsAHungryPetTo3000_WithItsTamer() {
        Feed();
        Assert.Multiple(() => {
            Assert.That(Syncs(test), Is.EqualTo(new[] { (feeder, 3000) }));
            Assert.That(pet.TamerId, Is.EqualTo(feeder));
            Assert.That(LastFeed.Targets[PetObjectId].Damage.Single(), Is.EqualTo((DamageType.Normal, -1000L)), "the hit counts the candy's points");
        });
    }

    // 3000 falls to 2900 at once and by 100 a second after that; the pet is hungry again 29 s later.
    [Test]
    public void AFedPet_GrowsHungryAgainBy100ASecond() {
        Feed();
        Run(10_000);
        List<(int Tamer, int Point)> first = Syncs(test);
        Assert.That(first, Is.EqualTo(Enumerable.Range(0, 11).Select(i => (feeder, 3000 - 100 * i))));
        Run(18_900);
        Assert.That(Syncs(test)[^1], Is.EqualTo((feeder, 100)));
        Assert.That(pet.BattleState.TargetId, Is.EqualTo(feeder));
        Run(200);
        Assert.Multiple(() => {
            Assert.That(Syncs(test), Is.EqualTo(new[] { (0, 0) }), "one sync takes the tamer away");
            Assert.That((pet.TamerId, pet.TamingPoint, pet.BattleState.TargetId), Is.EqualTo((0, 0, 0)));
        });
        Run(3000);
        Assert.That(Syncs(test), Is.Empty);
    }

    // A pet that was hungry again takes a first candy again.
    [Test]
    public void AHungryPetAgain_IsFedAnew() {
        Feed();
        Run(31_000);
        test.TakeSent();
        Feed();
        Assert.That(Syncs(test), Is.EqualTo(new[] { (feeder, 3000) }));
        Run(50);
        Assert.That(Syncs(test), Is.EqualTo(new[] { (feeder, 2900) }));
    }

    // One candy every 1.5 s fills the gauge although it falls, and a full gauge waits for its trap.
    [Test]
    public void CandiesOutrunTheFall_AndAFullGaugeHolds() {
        int candies = 0;
        while (pet.TamingPoint < 10000 && candies < 20) {
            Feed();
            candies++;
            if (pet.TamingPoint < 10000) {
                Run(1500);
            }
        }
        Assert.That((pet.TamingPoint, candies), Is.EqualTo((10000, 10)));
        test.TakeSent();
        Run(60_000, 100);
        Assert.That((pet.TamingPoint, pet.TamerId, Syncs(test).Count), Is.EqualTo((10000, feeder, 0)));
    }

    // As the original server played it: the snare on a pet at 2900 brought 2901, a hit of 0, and the caught pet. A full
    // gauge here would have the client call the pet Docile and ask for a snare as it is caught (petactor.cpp:555).
    [Test]
    public void ASnareThatCatchesAtOnce_AddsAPoint() {
        SetUpCatch();
        Feed();
        Run(50);
        Assert.That(Syncs(test)[^1], Is.EqualTo((feeder, 2900)));
        Snare();
        List<byte[]> sent = test.TakeSent().ToList();
        byte[] sync = sent.Single(packet => TestGameSession.Op(packet) == SendOp.SyncPetTamingPoint);
        Assert.Multiple(() => {
            Assert.That((BitConverter.ToInt32(sync, 6), BitConverter.ToInt32(sync, 10)), Is.EqualTo((feeder, 2901)));
            Assert.That(LastFeed.Targets[PetObjectId].Damage.Single(), Is.EqualTo((DamageType.Normal, 0L)));
            Assert.That(pet.IsDead, Is.True);
            Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.FieldAddItem), Is.EqualTo(1));
        });
    }

    // The item of a caught pet as recorded: kind 3200, at its own place, without the trap's effect.
    [Test]
    public void ACaughtPetsItem_LiesWhereThePetWas() {
        SetUpCatch();
        Feed();
        Run(50);
        Snare();
        byte[] sent = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.FieldAddItem);
        var reader = new ByteReader(sent, 2);
        reader.Skip(12); // object id, item id, amount
        reader.Skip(ClientVersion.IsGms2 ? 8 * reader.ReadByte() : 8); // the receiver
        reader.Skip(12); // the position
        reader.Skip(ClientVersion.IsGms2 ? 8 : 4); // the source
        reader.Skip(5); // the drop type and the rarity
        Assert.That((reader.ReadShort(), reader.ReadBool(), reader.ReadBool()), Is.EqualTo(((short) 3200, true, false)));
    }

    // What a catch reads that the fixture does not set.
    private void SetUpCatch() {
        test.Register(TestGameSession.Metadata(61000002, type: 11, slotMax: 1));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry>()));
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>>()));
    }

    // A candy just before the pet is hungry leaves it as fed as one just after.
    [Test]
    public void ALateCandy_GivesNoLessThanAFirstOne() {
        Feed();
        Run(28_500);
        Assert.That(Syncs(test)[^1], Is.EqualTo((feeder, 100)));
        Feed();
        Assert.That(Syncs(test), Is.EqualTo(new[] { (feeder, 3000) }));
    }

    // Two snares on their way at once: the second one meets a pet that is caught.
    [Test]
    public void ACaughtPet_IsNotCaughtTwice() {
        SetUpCatch();
        Feed();
        Snare();
        test.TakeSent();
        Snare();
        Assert.Multiple(() => {
            Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.FieldAddItem).And.Not.Contain(SendOp.SyncPetTamingPoint));
            Assert.That(LastFeed.Targets, Is.Empty);
        });
    }

    // Each way a fed pet loses its tamer: one sync of tamer 0 and points 0, with a full gauge too.
    [TestCase("out of range")]
    [TestCase("left the field")]
    [TestCase("dead")]
    public void ATamerGone_TheSizeIsTakenBack(string how) {
        TestGameSession other = Another(77, -100);
        Feed(20000);
        Run(600);
        test.TakeSent();
        other.TakeSent();
        switch (how) {
            case "out of range":
                test.Session.Player.Position = new Vector3(-3000, 0, 0);
                break;
            case "left the field":
                Field.Players.TryRemove(feeder, out _);
                break;
            default:
                typeof(FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, true);
                Assert.That(test.Session.Player.IsDead, Is.True);
                break;
        }
        Run(1200);
        Assert.Multiple(() => {
            Assert.That(Syncs(other), Is.EqualTo(new[] { (0, 0) }));
            Assert.That((pet.TamerId, pet.TamingPoint, pet.BattleState.TargetId), Is.EqualTo((0, 0, 0)));
        });
    }

    // A field without players updates no pet: the leave itself ends the feeding, or the next one to enter would be sent a
    // pet that is still fed.
    [Test]
    public void ATamerWhoLeaves_EndsTheFeedingAtOnce() {
        FieldEntryTests.Complete(Field);
        typeof(FieldManager).GetField("<Rps>k__BackingField", Any)!.SetValue(Field, new RpsMatchTable());
        typeof(FieldManager).GetField("<CoupleDance>k__BackingField", Any)!.SetValue(Field, new CoupleDanceMatchTable());
        test.Session.Ride = new RideManager(test.Session);
        TestGameSession other = Another(77, -100);
        other.Session.Ride = new RideManager(other.Session);
        Feed();
        other.TakeSent();
        Assert.That(Field.RemovePlayer(77, out _), Is.True);
        Assert.That((pet.TamerId, pet.TamingPoint), Is.EqualTo((feeder, 3000)), "another player's leave");
        Field.Players[77] = other.Session.Player;

        Assert.That(Field.RemovePlayer(feeder, out _), Is.True);
        Assert.Multiple(() => {
            Assert.That((pet.TamerId, pet.TamingPoint), Is.EqualTo((0, 0)));
            Assert.That(Syncs(other), Is.EqualTo(new[] { (0, 0) }));
        });
    }

    // A player keeps the object id from map to map, but each entry makes a new FieldPlayer.
    [Test]
    public void ATamerWhoComesBack_FindsAHungryPet() {
        Feed();
        Run(600);
        Field.Players.TryRemove(feeder, out _);
        TestGameSession back = Another(feeder, 100);
        Run(100);
        Assert.Multiple(() => {
            Assert.That(Syncs(back), Is.EqualTo(new[] { (0, 0) }));
            Assert.That(pet.TamerId, Is.EqualTo(0));
        });
    }

    // The pet is with the player who fed it, also with another one nearer, whose candy it does not take.
    [Test]
    public void AFedPet_StaysWithItsTamer() {
        TestGameSession other = Another(77, 850);
        Feed();
        Run(600);
        Assert.That(pet.BattleState.TargetId, Is.EqualTo(feeder));
        other.TakeSent();
        int point = pet.TamingPoint;
        Feed(caster: other.Session.Player);
        Assert.Multiple(() => {
            Assert.That((pet.TamerId, pet.TamingPoint), Is.EqualTo((feeder, point)));
            Assert.That(other.TakeSentOps(), Does.Contain(SendOp.Notice));
        });
    }

    // FieldAddPet names no tamer, so a player who comes later gets the sync after it; a hungry pet has none.
    [TestCase(true)]
    [TestCase(false)]
    public void APlayerWhoComesLater_GetsTheTamer(bool fed) {
        if (fed) {
            Feed();
        }
        TestGameSession late = Another(77, 100);
        Field.Players.TryRemove(77, out _);
        FieldEntryTests.Complete(Field);
        FieldEntryTests.Prepare(test.Session);
        FieldEntryTests.Prepare(late.Session);
        test.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        late.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        late.TakeSent();
        Field.OnAddPlayer(late.Session.Player);
        List<byte[]> sent = late.TakeSent().ToList();
        int added = sent.FindIndex(packet => TestGameSession.Op(packet) == SendOp.FieldAddPet);
        Assert.That(added, Is.Not.Negative);
        bool synced = TestGameSession.Op(sent[added + 1]) == SendOp.SyncPetTamingPoint;
        Assert.That(synced, Is.EqualTo(fed));
        if (fed) {
            Assert.That((BitConverter.ToInt32(sent[added + 1], 6), BitConverter.ToInt32(sent[added + 1], 10)), Is.EqualTo((feeder, 3000)));
        }
    }
}
