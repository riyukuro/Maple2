using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game;

// A map's NPC spawn point as the field runs it: spawn at field creation, regen checks on its own clock, the cap by
// the list's counts, and a point a combine group owns staying quiet.
public class SpawnPointNpcEntityTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MobA = 21001015;
    private const int MobB = 21001016;
    private const int PointId = 7;

    private void StartField(params NpcMetadata[] npcs) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldPet>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int,
            IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, TriggerNpcSpawnTests.NpcTable(npcs));
        // The storage is made without its constructor: its pet indexes start unset (no npc has a pet row).
        typeof(ItemMetadataStorage).GetField("petLookup", Any)!.SetValue(Field.ItemMetadata, new ConcurrentMultiDictionary<int, int, PetMetadata>());
        typeof(ItemMetadataStorage).GetField("petToItem", Any)!.SetValue(Field.ItemMetadata, new ConcurrentDictionary<int, ItemMetadata>());
        test.TakeSent();
    }

    private static SpawnPointNPC Point(int regen, bool onCreate, int npcCount, params (int Id, int Count)[] list) {
        return new SpawnPointNPC("p", PointId, new Vector3(100, 200, 0), Vector3.Zero, true, onCreate, 0,
            list.Select(entry => new SpawnPointNPCListEntry(entry.Id, entry.Count)).ToList(), regen, null, npcCount);
    }

    private int Alive(int npcId) => Field.GetActorsBySpawnId(PointId).OfType<FieldNpc>().Count(npc => npc.Value.Id == npcId);

    [Test]
    public void SpawnOnCreate_FillsTheListAndTagsTheNpcs() {
        StartField(TriggerNpcSpawnTests.Npc(MobA, 0), TriggerNpcSpawnTests.Npc(MobB, 0));
        var point = new FieldSpawnPointNpc(Field, 1000, Point(10, true, 0, (MobA, 2), (MobB, 1)));

        point.SpawnOnCreate();

        Assert.Multiple(() => {
            Assert.That(Alive(MobA), Is.EqualTo(2));
            Assert.That(Alive(MobB), Is.EqualTo(1));
            Assert.That(Sent(SendOp.FieldAddNpc), Has.Count.EqualTo(3));
        });
    }

    [Test]
    public void SpawnOnCreate_NotSet_SpawnsNothing() {
        StartField(TriggerNpcSpawnTests.Npc(MobA, 0));
        var point = new FieldSpawnPointNpc(Field, 1000, Point(10, false, 0, (MobA, 1)));

        point.SpawnOnCreate();

        Assert.That(Alive(MobA), Is.EqualTo(0));
    }

    [Test]
    public void GroupSpawnedPoint_DoesNotFillOnCreateOrOnItsOwnClock() {
        StartField(TriggerNpcSpawnTests.Npc(MobA, 0));
        var point = new FieldSpawnPointNpc(Field, 1000, Point(10, true, 0, (MobA, 1)), groupSpawned: true);

        point.SpawnOnCreate();
        point.Update(1000);
        point.Update(100000);

        Assert.Multiple(() => {
            Assert.That(point.GroupSpawned, Is.True);
            Assert.That(Alive(MobA), Is.EqualTo(0));
        });
    }

    [Test]
    public void Update_RegenChecksOnTheRegenClock_AndRefillsAfterADeath() {
        StartField(TriggerNpcSpawnTests.Npc(MobA, 0));
        var point = new FieldSpawnPointNpc(Field, 1000, Point(10, false, 0, (MobA, 1)));

        point.Update(0);
        Assert.That(Alive(MobA), Is.EqualTo(1), "first check fills the point");
        FieldNpc npc = Field.GetActorsBySpawnId(PointId).OfType<FieldNpc>().Single();
        Field.Npcs.TryRemove(npc.ObjectId, out _);
        Field.Mobs.TryRemove(npc.ObjectId, out _);
        point.Update(9999);
        Assert.That(Alive(MobA), Is.EqualTo(0), "before the next check nothing comes");
        point.Update(10000);
        Assert.That(Alive(MobA), Is.EqualTo(1), "the next check refills it");
        point.Update(20000);
        Assert.That(Alive(MobA), Is.EqualTo(1), "a full point stays full");
    }

    [Test]
    public void Update_NoRegenTime_NeverSpawns() {
        StartField(TriggerNpcSpawnTests.Npc(MobA, 0));
        var point = new FieldSpawnPointNpc(Field, 1000, Point(0, true, 0, (MobA, 1)));

        point.Update(1000000);

        Assert.That(Alive(MobA), Is.EqualTo(0));
    }

    [Test]
    public void TriggerSpawn_NpcCountCapsTheList() {
        StartField(TriggerNpcSpawnTests.Npc(MobA, 0));
        var capped = new FieldSpawnPointNpc(Field, 1000, Point(10, false, 1, (MobA, 3)));

        capped.TriggerSpawn();
        capped.TriggerSpawn();
        Assert.That(Alive(MobA), Is.EqualTo(1));
    }

    // An xblock point with no SpawnPointID is spawn id 0, which every such point of the map shares. 63000056 has three
    // of the slime, one each with NpcCount 1: each counts only what it put up, so the one whose npc went refills on
    // its next check while the other two stay up.
    [Test]
    public void PointsOfSpawnIdZero_EachRefillsOnItsOwn() {
        StartField(TriggerNpcSpawnTests.Npc(MobA, 0));
        FieldSpawnPointNpc[] points = Enumerable.Range(0, 3)
            .Select(i => new FieldSpawnPointNpc(Field, 1000 + i, Point(10, true, 1, (MobA, 1)) with { SpawnPointId = 0 }))
            .ToArray();
        foreach (FieldSpawnPointNpc point in points) point.SpawnOnCreate();
        int AliveAtZero() => Field.GetActorsBySpawnId(0).OfType<FieldNpc>().Count(npc => npc.Value.Id == MobA);
        Assert.That(AliveAtZero(), Is.EqualTo(3));

        FieldNpc gone = Field.GetActorsBySpawnId(0).OfType<FieldNpc>().First();
        Field.Npcs.TryRemove(gone.ObjectId, out _);
        Field.Mobs.TryRemove(gone.ObjectId, out _);
        foreach (FieldSpawnPointNpc point in points) point.Update(0);

        Assert.That(AliveAtZero(), Is.EqualTo(3), "the emptied point refills; the full ones add none");
    }

    private const int SlimePet = 61000002;

    // The slime's pet row (npc 61000002) and its item (61000002, Property.PetId 61000002).
    private void RegisterSlimePet() {
        test.RegisterPet(SlimePet);
        ItemMetadata item = TestGameSession.Metadata(SlimePet);
        var petToItem = (ConcurrentDictionary<int, ItemMetadata>) typeof(ItemMetadataStorage).GetField("petToItem", Any)!.GetValue(Field.ItemMetadata)!;
        petToItem[SlimePet] = item with { Property = item.Property with { PetId = SlimePet } };
        // A wild pet runs the taming AI.
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.AiTable(new AiMetadata(Constant.PetFieldAiPath, [], [], [], [])));
    }

    // 63000056's points name the hungry slime 61000002, an npc with a pet row: it comes as a wild pet the candy and
    // trap skills can find (FieldAddPet), not as a monster (FieldAddNpc).
    [Test]
    public void PetNpcOnAPoint_ComesAsAWildPet() {
        StartField(TriggerNpcSpawnTests.Npc(SlimePet, 0));
        RegisterSlimePet();
        var point = new FieldSpawnPointNpc(Field, 1000, Point(180, true, 1, (SlimePet, 1)) with { SpawnPointId = 0 });

        point.SpawnOnCreate();

        Assert.Multiple(() => {
            Assert.That(Field.Pets.Values.Select(pet => (pet.Value.Id, pet.OwnerId, pet.SpawnPointId)).ToArray(), Is.EqualTo(new[] { (SlimePet, 0, 0) }));
            Assert.That(Field.Mobs, Is.Empty);
            Assert.That(Field.Npcs.Values.Where(npc => npc.Value.Id == SlimePet), Is.Empty);
            Assert.That(Sent(SendOp.FieldAddPet), Has.Count.EqualTo(1));
            Assert.That(Sent(SendOp.FieldAddNpc), Is.Empty);
        });
    }

    // A wild pet's FieldAddPet carries its npc's model scale and level 1, as retail sends for every wild pet (the
    // hungry slime at its row scale 0.64, never its npc level 50).
    [Test]
    public void WildPet_AddsAtItsModelScaleAndLevelOne() {
        NpcMetadata slime = TriggerNpcSpawnTests.Npc(SlimePet, 0);
        StartField(slime with { Model = slime.Model with { Scale = 0.64f }, Basic = slime.Basic with { Level = 50 } });
        RegisterSlimePet();
        var point = new FieldSpawnPointNpc(Field, 1000, Point(180, true, 1, (SlimePet, 1)) with { SpawnPointId = 0 });

        point.SpawnOnCreate();

        ByteReader add = Sent(SendOp.FieldAddPet).Single();
        add.Skip(12 + 24); // object, skin and npc ids; position and direction
        float scale = add.ReadFloat();
        Assert.That(add.ReadInt(), Is.Zero, "no owner");
        add.Skip(1 + 3 * (8 + 4) + 8 + 1); // stats, item uid, byte
        Assert.Multiple(() => {
            Assert.That(scale, Is.EqualTo(0.64f));
            Assert.That(add.ReadShort(), Is.EqualTo(1));
        });
    }

    // A summoned pet's FieldAddPet carries its npc's model scale too (retail sends the owned hungry slime at 0.64).
    [Test]
    public void SummonedPet_AddsAtItsModelScale() {
        NpcMetadata slime = TriggerNpcSpawnTests.Npc(SlimePet, 0);
        StartField(slime with { Model = slime.Model with { Scale = 0.64f } });
        RegisterSlimePet();
        ItemMetadata metadata = TestGameSession.Metadata(SlimePet, type: 11, slotMax: 1);
        var item = new Item(metadata with { Property = metadata.Property with { PetId = SlimePet } });

        FieldPet? pet = Field.SpawnPet(item, new Vector3(100, 200, 900), Vector3.Zero, player: test.Session.Player);

        Assert.That(pet, Is.Not.Null);
        try {
            Assert.That(pet!.Scale, Is.EqualTo(0.64f));
        } finally {
            pet!.Dispose();
        }
    }

    // A caught (or otherwise gone) pet comes back on the point's next regen check, not before.
    [Test]
    public void PetNpcOnAPoint_ComesBackOnTheRegenClockAfterACatch() {
        StartField(TriggerNpcSpawnTests.Npc(SlimePet, 0));
        RegisterSlimePet();
        var point = new FieldSpawnPointNpc(Field, 1000, Point(180, true, 1, (SlimePet, 1)) with { SpawnPointId = 0 });
        point.SpawnOnCreate();
        point.Update(0);
        Assert.That(Field.Pets, Has.Count.EqualTo(1), "a full point adds none");

        Field.RemovePet(Field.Pets.Keys.Single());
        point.Update(179999);
        Assert.That(Field.Pets, Is.Empty, "before the next check nothing comes");
        point.Update(180000);
        Assert.That(Field.Pets, Has.Count.EqualTo(1), "the next check brings a new pet");
    }
}
