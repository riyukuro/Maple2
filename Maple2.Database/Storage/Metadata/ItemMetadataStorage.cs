using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Context;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public class ItemMetadataStorage : MetadataStorage<int, ItemMetadata>, ISearchable<ItemMetadata> {
    private const int CACHE_SIZE = 40000; // ~34k total items

    private readonly ConcurrentDictionary<int, ItemMetadata> petToItem = new();
    private readonly ConcurrentMultiDictionary<int, int, PetMetadata> petLookup = new();
    private volatile IReadOnlyList<(int TrophyId, int Grade)>? housingTrophies;

    public ItemMetadataStorage(MetadataContext context) : base(context, CACHE_SIZE) {
        IndexPets();

        foreach (PetMetadata metadata in Context.PetMetadata) {
            petLookup.TryAdd(metadata.Id, metadata.NpcId, metadata);
        }
    }

    public bool TryGet(int id, [NotNullWhen(true)] out ItemMetadata? item) {
        if (Cache.TryGet(id, out item)) {
            return true;
        }

        item = ReadOnce(id, context => {
            if (Cache.TryGet(id, out ItemMetadata? held)) {
                return held;
            }

            ItemMetadata? row = context.ItemMetadata.Find(id);
            if (row != null) {
                Cache.AddReplace(id, row);
            }
            return row;
        });
        return item != null;
    }

    // Reads the items of a list ahead, in one query for each thousand instead of one for each item. TryGet finds them after.
    public void Load(IEnumerable<int> ids) {
        foreach (int[] missing in ids.Distinct().Where(id => !Cache.TryGet(id, out _)).Chunk(1000)) {
            foreach (ItemMetadata row in Read(context => context.ItemMetadata.Where(item => missing.Contains(item.Id)).ToList())) {
                Cache.AddReplace(row.Id, row);
            }
        }
    }

    public bool TryGetPet(int petId, [NotNullWhen(true)] out ItemMetadata? item) {
        return petToItem.TryGetValue(petId, out item);
    }

    public bool TryGetPet(int petId, [NotNullWhen(true)] out PetMetadata? pet) {
        return petLookup.TryGetKey1(petId, out pet);
    }

    public bool TryGetPetByNpcId(int npcId, [NotNullWhen(true)] out PetMetadata? pet) {
        return petLookup.TryGetKey2(npcId, out pet);
    }

    // The (trophy id, grade) pairs that housing items ask for (<housing trophyID trophyLevel>).
    public IReadOnlyList<(int TrophyId, int Grade)> HousingTrophies() {
        IReadOnlyList<(int, int)>? result = housingTrophies;
        if (result != null) {
            return result;
        }
        lock (Context) {
            result = Context.ItemMetadata
                .FromSql($"SELECT * FROM `item` WHERE JSON_EXTRACT(Housing, '$.TrophyId') > 0")
                .AsNoTracking()
                .ToList()
                .Select(item => (item.Housing!.TrophyId, item.Housing.TrophyLevel))
                .Distinct().Order().ToList();
        }
        housingTrophies = result;
        return result;
    }

    public override void InvalidateCache() {
        base.InvalidateCache();
        housingTrophies = null;
        IndexPets();
    }

    public List<ItemMetadata> Search(string name) {
        return Read(context => context.ItemMetadata
            .Where(item => EF.Functions.Like(item.Name!, $"%{name}%"))
            .ToList());
    }

    private void IndexPets() {
        petToItem.Clear();

        lock (Context) {
            List<ItemMetadata> result = Context.ItemMetadata
                .FromSql($"SELECT * FROM `item` WHERE JSON_EXTRACT(Property, '$.PetId') > 0")
                .ToList();

            foreach (ItemMetadata item in result) {
                Cache.AddReplace(item.Id, item);
                IndexPetItem(petToItem, item);
            }
        }
    }

    // Adds an item that names a pet (Property.PetId) to the pet-to-item index TryGetPet reads: a pet named by several
    // items keeps its own (PetRules.PetItemFirst), whatever the row order.
    public static void IndexPetItem(IDictionary<int, ItemMetadata> index, ItemMetadata item) {
        if (!index.TryGetValue(item.Property.PetId, out ItemMetadata? held) || PetRules.PetItemFirst(item.Property.PetId, item.Id, held.Id)) {
            index[item.Property.PetId] = item;
        }
    }
}
