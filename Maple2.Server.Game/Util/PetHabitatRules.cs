using Maple2.Model.Metadata;

namespace Maple2.Server.Game.Util;

// The wild pet a region spawn's npc brings on the spawn's pet roll (FieldMobSpawn). petspawninfo.xml binds a pet to a
// region npc per field (MapMetadataSpawn.PetIds), and that row comes first. The client's fieldmetadata.xml also lists
// the fields each pet lives in (FieldMetaTable.FieldPets, the Pet Album's habitats), and some of those fields have no
// petspawninfo row: 63000056 (the pet guide's hungry slime, 61000002, which quest 90000792 asks the player to pacify)
// and the Kritias fields of 18 pets (2020001 to 2020051). Retail has those pets wild on those fields, each beside the
// region mob of its own model (61000153 among the 25020003 of 2020029). The petspawninfo rows bind the same way: 336 of
// the 337 rows pair a pet with an npc of the pet's model. So an npc without a row brings the field's listed pet whose
// npc has the npc's model, and none when no listed pet has.
public static class PetHabitatRules {
    // petModel: the model of a pet's npc (PetMetadata.NpcId's NpcMetadata.Model.Name), null when unknown.
    public static int? PetOf(NpcMetadata npc, IReadOnlyDictionary<int, int> petIds, IReadOnlyList<int>? fieldPets,
                             Func<int, string?> petModel) {
        if (petIds.TryGetValue(npc.Id, out int petId)) {
            return petId;
        }
        if (fieldPets == null || string.IsNullOrEmpty(npc.Model.Name)) {
            return null;
        }
        foreach (int pet in fieldPets) {
            if (string.Equals(petModel(pet), npc.Model.Name, StringComparison.OrdinalIgnoreCase)) {
                return pet;
            }
        }
        return null;
    }

    // How many wild pets a row brings when its group is full again (on field entry, and after each refill): a row with
    // a pet rate keeps its pet population in the field, so it brings the pets that are missing. The rate is no per-refill
    // chance: where a field is seen in play (the shared fields of the KMS and GMS2 clients), a row's pets stand at
    // 0.8 to 0.9 of the row's pet population whether its rate is 1000 or 5000 (one roll per refill gives 0.1 of it, one roll
    // per mob 0.4), so the pets collect up to the cap and stay there until they are tamed or removed.
    public static int PetsToBring(int petSpawnRate, int petPopulation, int petKinds, int petsAlive) {
        if (petSpawnRate <= 0 || petKinds <= 0) {
            return 0;
        }
        return Math.Max(0, petPopulation - petsAlive);
    }
}
