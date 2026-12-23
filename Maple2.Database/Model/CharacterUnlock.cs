using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

internal class CharacterUnlock {
    public long CharacterId { get; set; }
    public required ISet<int> Maps { get; set; }
    public required ISet<int> Taxis { get; set; }
    public required ISet<int> Titles { get; set; }
    public required IList<int> Emotes { get; set; }
    public required IDictionary<int, long> StickerSets { get; set; }
    public required IDictionary<int, bool> MasteryRewardsClaimed { get; set; }
    public required IDictionary<int, DungeonRankReward> DungeonRankRewards { get; set; }
    public required IDictionary<int, short> Pets { get; set; }
    public required IList<FishEntry> FishAlbum { get; set; }
    public required ISet<int> InteractedObjects { get; set; }
    public required IDictionary<int, byte> CollectedItems { get; set; }
    // Null in rows from before the column (AddFamePoints).
    public IDictionary<AllianceType, int>? FamePoints { get; set; }
    // Null in rows from before the column (AddFameLogs).
    public IDictionary<int, long>? FameLogs { get; set; }
    // Null in rows from before the column (AddEmoteStates).
    public IDictionary<int, Maple2.Model.Game.EmoteState>? EmoteStates { get; set; }
    public required InventoryExpand Expand { get; set; }
    public short HairSlotExpand { get; set; }
    public DateTime LastModified { get; set; }

    public static implicit operator CharacterUnlock(Maple2.Model.Game.Unlock? other) {
        return other == null ? new CharacterUnlock {
            Maps = new SortedSet<int>(),
            Taxis = new SortedSet<int>(),
            Titles = new SortedSet<int>(),
            Emotes = new List<int>(),
            StickerSets = new Dictionary<int, long>(),
            MasteryRewardsClaimed = new Dictionary<int, bool>(),
            Pets = new SortedDictionary<int, short>(),
            FishAlbum = new List<FishEntry>(),
            Expand = new InventoryExpand(),
            InteractedObjects = new SortedSet<int>(),
            CollectedItems = new Dictionary<int, byte>(),
            FamePoints = new Dictionary<AllianceType, int>(),
            FameLogs = new Dictionary<int, long>(),
            EmoteStates = new Dictionary<int, Maple2.Model.Game.EmoteState>(),
            DungeonRankRewards = new Dictionary<int, DungeonRankReward>(),
        } : new CharacterUnlock {
            // Every collection is a copy: a session's save writes them on another thread than the one that changes them.
            LastModified = other.LastModified,
            Expand = new InventoryExpand {
                Gear = other.Expand.GetValueOrDefault(InventoryType.Gear),
                Outfit = other.Expand.GetValueOrDefault(InventoryType.Outfit),
                Mount = other.Expand.GetValueOrDefault(InventoryType.Mount),
                Catalyst = other.Expand.GetValueOrDefault(InventoryType.Catalyst),
                FishingMusic = other.Expand.GetValueOrDefault(InventoryType.FishingMusic),
                Quest = other.Expand.GetValueOrDefault(InventoryType.Quest),
                Gemstone = other.Expand.GetValueOrDefault(InventoryType.Gemstone),
                Misc = other.Expand.GetValueOrDefault(InventoryType.Misc),
                LifeSkill = other.Expand.GetValueOrDefault(InventoryType.LifeSkill),
                Pets = other.Expand.GetValueOrDefault(InventoryType.Pets),
                Consumable = other.Expand.GetValueOrDefault(InventoryType.Consumable),
                Currency = other.Expand.GetValueOrDefault(InventoryType.Currency),
                Badge = other.Expand.GetValueOrDefault(InventoryType.Badge),
                Lapenshard = other.Expand.GetValueOrDefault(InventoryType.Lapenshard),
                Fragment = other.Expand.GetValueOrDefault(InventoryType.Fragment),
            },
            HairSlotExpand = other.HairSlotExpand,
            Maps = new SortedSet<int>(other.Maps),
            Taxis = new SortedSet<int>(other.Taxis),
            Titles = new SortedSet<int>(other.TitlesCopy()), // copied under the lock the title writers hold
            Emotes = other.Emotes.ToList(),
            StickerSets = new Dictionary<int, long>(other.StickerSets),
            MasteryRewardsClaimed = new Dictionary<int, bool>(other.MasteryRewardsClaimed),
            DungeonRankRewards = other.DungeonRankRewards.Values.Select<Maple2.Model.Game.Dungeon.DungeonRankReward, DungeonRankReward>(reward => reward).ToDictionary(reward => reward.Id),
            Pets = new SortedDictionary<int, short>(other.Pets),
            FishAlbum = other.FishAlbum.Values.Select<Maple2.Model.Game.FishEntry, FishEntry>(fish => fish).ToArray(),
            InteractedObjects = new SortedSet<int>(other.InteractedObjects),
            CollectedItems = new Dictionary<int, byte>(other.CollectedItems),
            FamePoints = new SortedDictionary<AllianceType, int>(other.FamePoints),
            FameLogs = new SortedDictionary<int, long>(other.FameLogs),
            EmoteStates = other.EmoteStates.ToDictionary(entry => entry.Key, entry => new Maple2.Model.Game.EmoteState {
                LearnTime = entry.Value.LearnTime,
                Favorite = entry.Value.Favorite,
            }),
        };
    }

    public static implicit operator Maple2.Model.Game.Unlock(CharacterUnlock? other) {
        if (other == null) {
            return new Maple2.Model.Game.Unlock();
        }

        var unlock = new Maple2.Model.Game.Unlock {
            LastModified = other.LastModified,
            Expand = new Dictionary<InventoryType, short> {
                {InventoryType.Gear, other.Expand.Gear},
                {InventoryType.Outfit, other.Expand.Outfit},
                {InventoryType.Mount, other.Expand.Mount},
                {InventoryType.Catalyst, other.Expand.Catalyst},
                {InventoryType.FishingMusic, other.Expand.FishingMusic},
                {InventoryType.Quest, other.Expand.Quest},
                {InventoryType.Gemstone, other.Expand.Gemstone},
                {InventoryType.Misc, other.Expand.Misc},
                {InventoryType.LifeSkill, other.Expand.LifeSkill},
                {InventoryType.Pets, other.Expand.Pets},
                {InventoryType.Consumable, other.Expand.Consumable},
                {InventoryType.Currency, other.Expand.Currency},
                {InventoryType.Badge, other.Expand.Badge},
                {InventoryType.Lapenshard, other.Expand.Lapenshard},
                {InventoryType.Fragment, other.Expand.Fragment},
            },
            HairSlotExpand = other.HairSlotExpand,
        };

        unlock.Maps.UnionWith(other.Maps);
        unlock.Taxis.UnionWith(other.Taxis);
        unlock.Titles.UnionWith(other.Titles);
        unlock.InteractedObjects.UnionWith(other.InteractedObjects);

        foreach (int emoteId in other.Emotes) {
            unlock.Emotes.Add(emoteId);
        }
        foreach ((int groupId, long expiration) in other.StickerSets) {
            unlock.StickerSets[groupId] = expiration;
        }
        foreach ((int rewardId, bool isClaimed) in other.MasteryRewardsClaimed) {
            unlock.MasteryRewardsClaimed[rewardId] = isClaimed;
        }
        foreach ((int petId, short rarity) in other.Pets) {
            unlock.Pets[petId] = rarity;
        }
        foreach (FishEntry entry in other.FishAlbum) {
            unlock.FishAlbum[entry.Id] = entry;
        }
        foreach ((int itemId, byte quantity) in other.CollectedItems) {
            unlock.CollectedItems[itemId] = quantity;
        }
        if (other.FamePoints != null) {
            foreach ((AllianceType alliance, int points) in other.FamePoints) {
                unlock.FamePoints[alliance] = points;
            }
        }
        if (other.EmoteStates != null) {
            foreach ((int emoteId, Maple2.Model.Game.EmoteState? state) in other.EmoteStates) {
                // A hand-edited row can hold an entry without a state ({"id":null}); it is left out.
                if (state != null) {
                    unlock.EmoteStates[emoteId] = state;
                }
            }
        }
        if (other.FameLogs != null) {
            foreach ((int logId, long time) in other.FameLogs) {
                unlock.FameLogs[logId] = time;
            }
        }
        // Null in rows from before the column (DungeonInfo).
        if (other.DungeonRankRewards != null) {
            foreach ((int rewardId, DungeonRankReward? reward) in other.DungeonRankRewards) {
                if (reward != null) {
                    unlock.DungeonRankRewards[rewardId] = reward;
                }
            }
        }

        return unlock;
    }

    public static void Configure(EntityTypeBuilder<CharacterUnlock> builder) {
        builder.ToTable("character-unlock");
        builder.HasKey(unlock => unlock.CharacterId);
        builder.OneToOne<CharacterUnlock, Character>()
            .HasForeignKey<CharacterUnlock>(unlock => unlock.CharacterId);
        builder.Property(unlock => unlock.Expand).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.Maps).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.Taxis).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.Titles).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.Emotes).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.StickerSets).HasJsonConversion();
        builder.Property(unlock => unlock.MasteryRewardsClaimed).HasJsonConversion();
        builder.Property(unlock => unlock.Pets).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.FishAlbum).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.InteractedObjects).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.CollectedItems).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.DungeonRankRewards).HasJsonConversion().IsRequired();
        builder.Property(unlock => unlock.FamePoints).HasJsonConversion();
        builder.Property(unlock => unlock.FameLogs).HasJsonConversion();
        builder.Property(unlock => unlock.EmoteStates).HasJsonConversion();

        builder.Property(unlock => unlock.LastModified).IsRowVersion();
    }
}

internal class InventoryExpand {
    public short Gear { get; set; }
    public short Outfit { get; set; }
    public short Mount { get; set; }
    public short Catalyst { get; set; }
    public short FishingMusic { get; set; }
    public short Quest { get; set; }
    public short Gemstone { get; set; }
    public short Misc { get; set; }
    public short LifeSkill { get; set; }
    public short Pets { get; set; }
    public short Consumable { get; set; }
    public short Currency { get; set; }
    public short Badge { get; set; }
    public short Lapenshard { get; set; }
    public short Fragment { get; set; }
}
