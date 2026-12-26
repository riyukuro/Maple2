using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// The wild pets a region spawn's npcs bring (PetHabitatRules): the petspawninfo row of the npc, else the pet the client
// lists for the field (fieldmetadata.xml <pet>) whose npc has the npc's model. 63000056 (the pet guide's Summer Leaf
// Hill) has five spawn points of tag pet guide slime (population 3, one pet at 5000 of 10000) and no petspawninfo row;
// its slime 29000309 and the slime pet 61000002 share the model 02020110_M_slime01, and fieldmetadata lists 61000002
// there. The spawn had no pet, so the hungry slime quest 90000792 asks for never came.
public class PetHabitatSpawnTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string GuideSlime = "pet guide slime"; // the regions' tag (Korean in the data)
    private const string SlimeModel = "02020110_M_slime01";
    private const int SlimePet = 61000002;

    private static NpcMetadata Npc(int id, string model, string[] mainTags) {
        NpcMetadata npc = TriggerNpcSpawnTests.Npc(id, 0);
        return npc with {
            Model = npc.Model with { Name = model },
            Basic = npc.Basic with { Difficulty = 11, MainTags = mainTags, SubTags = [] },
        };
    }

    // KR and NA npc data: 29000309 (main tag pet guide slime, level 11) and the pet's npc 61000002, both of the slime model.
    private static readonly NpcMetadata GuideMob = Npc(29000309, SlimeModel, [GuideSlime]);
    private static readonly NpcMetadata SlimePetNpc = Npc(SlimePet, SlimeModel, []);

    private void StartField(IReadOnlyDictionary<int, IReadOnlyList<int>>? fieldPets, params NpcMetadata[] npcs) {
        Start();
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field,
            TriggerNpcSpawnTests.NpcTable([..npcs, SlimePetNpc]));
        typeof(FieldManager).GetField("fieldMobSpawns", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldMobSpawn>());
        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>(), null, fieldPets));
        test.RegisterPet(SlimePet);
        // The storage is made without its constructor: its pet item index starts empty.
        FieldInfo petToItem = typeof(ItemMetadataStorage).GetField("petToItem", Any)!;
        var items = new ConcurrentDictionary<int, ItemMetadata> { [SlimePet] = TestGameSession.Metadata(SlimePet) };
        petToItem.SetValue(Field.ItemMetadata, items);
    }

    private static int[] Pets(FieldMobSpawn spawn) {
        var pets = (WeightedSet<ItemMetadata>) typeof(FieldMobSpawn).GetField("pets", Any)!.GetValue(spawn)!;
        return pets.Select(entry => entry.Item1.Id).Order().ToArray();
    }

    // 63000056's row: tag pet guide slime, difficulty 10 to 11, population 3, one pet at 5000.
    private static MapMetadataSpawn Row(IReadOnlyDictionary<int, int> petIds) => new(1, 10, 11, 3, 10, [GuideSlime], 1, 5000, petIds);

    private FieldMobSpawn Add(MapMetadataSpawn row, params int[] npcIds) {
        FieldMobSpawn? spawn = Field.AddMobSpawn(row, new Ms2RegionSpawn(1, false, Vector3.Zero, Vector3.Zero), npcIds);
        Assert.That(spawn, Is.Not.Null);
        return spawn!;
    }

    [Test]
    public void FieldListedPet_OfTheMobsModel_Spawns() {
        StartField(null, GuideMob);
        var fieldPets = new Dictionary<int, IReadOnlyList<int>> { [Field.MapId] = [SlimePet] };
        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>(), null, fieldPets));

        Assert.That(Pets(Add(Row(new Dictionary<int, int>()), GuideMob.Id)), Is.EqualTo(new[] { SlimePet }));
    }

    // A listed pet of another model is not brought by the mob; a field without listed pets brings none.
    [Test]
    public void FieldListedPet_OfAnotherModel_DoesNotSpawn() {
        NpcMetadata other = Npc(29000310, "02020111_M_slime02", [GuideSlime]);
        StartField(null, other);
        var fieldPets = new Dictionary<int, IReadOnlyList<int>> { [Field.MapId] = [SlimePet] };
        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>(), null, fieldPets));
        Assert.That(Pets(Add(Row(new Dictionary<int, int>()), other.Id)), Is.Empty);

        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>()));
        Assert.That(Pets(Add(Row(new Dictionary<int, int>()), other.Id)), Is.Empty);
    }

    // petspawninfo names 100 pets that never came out (KR and global): their item is in the data, their pet row is
    // not. Picked, such a pet does not come, and the group had none though another of its pets could.
    [Test]
    public void PetWithoutAPetRow_IsNotPicked() {
        const int unreleased = 61000024;
        NpcMetadata other = Npc(29000310, "02020111_M_slime02", [GuideSlime]);
        StartField(null, GuideMob, other);
        FieldInfo petToItem = typeof(ItemMetadataStorage).GetField("petToItem", Any)!;
        ((ConcurrentDictionary<int, ItemMetadata>) petToItem.GetValue(Field.ItemMetadata)!)[unreleased] = TestGameSession.Metadata(unreleased);
        var petIds = new Dictionary<int, int> { [GuideMob.Id] = SlimePet, [other.Id] = unreleased };

        Assert.That(Pets(Add(Row(petIds), GuideMob.Id, other.Id)), Is.EqualTo(new[] { SlimePet }));
        Assert.That(Pets(Add(Row(petIds), other.Id)), Is.Empty);
    }

    // The petspawninfo row of the npc comes first, whatever its model; a row without a pet rate reads no field pets.
    [Test]
    public void PetSpawnInfoRow_ComesFirst() {
        NpcMetadata other = Npc(29000310, "02020111_M_slime02", [GuideSlime]);
        StartField(null, other);
        Assert.That(Pets(Add(Row(new Dictionary<int, int> { [other.Id] = SlimePet }), other.Id)), Is.EqualTo(new[] { SlimePet }));
        Assert.That(PetHabitatRules.PetOf(GuideMob, new Dictionary<int, int>(), [SlimePet], _ => SlimeModel), Is.EqualTo(SlimePet));
        Assert.That(PetHabitatRules.PetOf(GuideMob, new Dictionary<int, int>(), null, _ => SlimeModel), Is.Null);
    }
}
