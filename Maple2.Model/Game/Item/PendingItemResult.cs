using System.Diagnostics.CodeAnalysis;
using Maple2.Model.Enum;

namespace Maple2.Model.Game;

// The windows that show a paid result against the item's old options and wait for the player's choice. The first two
// are the kinds of the attribute window's own packets (ChangeAttributes 5 and 6). CardPicks is no item's result: the
// picks a paid shuffle of the card game still has (PendingItemResult.Picks). Nor is GuildPrice: mesos taken for a guild
// that the World has not made yet, nor GuildDonation: mesos taken for a guild's fund that the World has not raised yet,
// or has raised while the donor's reward is still to be given (PendingItemResult.OfMesos), nor GuildRename: a ticket taken
// for a guild's new name that the World has not stored yet (PendingItemResult.OfTicket).
public enum PendingItemKind : byte {
    GearOption = 1,
    PetOption = 2,
    Merge = 3,
    CardPicks = 4,
    GuildPrice = 5,
    GuildDonation = 6,
    GuildRename = 7,
}

// A paid result the player has not chosen yet: the options a change of attributes rolled (the Random group), or the
// one a merge rolled with the crystal that gave it (the Empowerment group). Each window has one, the latest.
public sealed record PendingItemResult(PendingItemKind Kind, long ItemUid, int ItemId, int Rarity, ItemStats.Option Option, int CrystalId = 0) {
    public static PendingItemKind OptionKind(bool pet) => pet ? PendingItemKind.PetOption : PendingItemKind.GearOption;

    public static PendingItemResult Change(Item changed) => new(OptionKind(changed.Type.IsPet), changed.Uid, changed.Id, changed.Rarity,
        Copy(changed.Stats![ItemStats.Type.Random]));

    public static PendingItemResult Merge(Item item, MergeRoll roll, int crystalId) {
        var stats = new ItemStats();
        stats.SetMergeOption(roll, crystalId);
        return new PendingItemResult(PendingItemKind.Merge, item.Uid, item.Id, item.Rarity, stats[ItemStats.Type.Empowerment], crystalId);
    }

    // The open picks of a card game: the game's id as the item's, the picks left as the rarity, and the deck indexes
    // already opened as the bits of the uid (an index past them may open again).
    public static PendingItemResult Picks(int gameId, int left, IEnumerable<int> opened) => new(PendingItemKind.CardPicks,
        opened.Where(index => index is >= 0 and < 63).Aggregate(0L, (bits, index) => bits | 1L << index), gameId, left,
        new ItemStats.Option([], []));

    // Mesos that wait for what the World stores for them (GuildPrice, GuildDonation): the mesos as the uid.
    public static PendingItemResult OfMesos(PendingItemKind kind, long mesos) => new(kind, mesos, 0, 0, new ItemStats.Option([], []));

    // The donations the World counted for the mesos of a GuildDonation: they are the item id. 0 while it has not.
    public int Donations => Kind == PendingItemKind.GuildDonation ? ItemId : 0;

    // A ticket that waits for the guild's new name: the uid of the taken one's stored row, with its id and rarity to make
    // it again should that row be gone. The item id stays 0, as for mesos that wait.
    public static PendingItemResult OfTicket(Item taken) => new(PendingItemKind.GuildRename, taken.Uid, 0, taken.Rarity, new ItemStats.Option([], []), taken.Id);

    public bool Opened(int index) => index is >= 0 and < 63 && (ItemUid & 1L << index) != 0;

    // The item the result was rolled for. A row that came back under another id or rarity is another item to it.
    public bool IsFor([NotNullWhen(true)] Item? item) => item != null && item.Uid == ItemUid && item.Id == ItemId && item.Rarity == Rarity;

    // The merge's option, as the merge window's packets take it.
    public MergeRoll Roll {
        get {
            foreach ((BasicAttribute attribute, BasicOption option) in Option.Basic) {
                return new MergeRoll(attribute, SpecialAttribute.None, option.Value);
            }
            foreach ((SpecialAttribute attribute, SpecialOption option) in Option.Special) {
                return new MergeRoll(null, attribute, option.Value);
            }
            return default;
        }
    }

    // The item as the new choice leaves it: only the group the result was rolled for changes.
    public Item PutOn(Item item) {
        Item chosen = item.Clone();
        chosen.Stats ??= new ItemStats();
        if (Kind == PendingItemKind.Merge) {
            chosen.Stats.SetMergeOption(Roll, CrystalId);
        } else {
            chosen.Stats[ItemStats.Type.Random] = Copy(Option);
        }
        return chosen;
    }

    private static ItemStats.Option Copy(ItemStats.Option option) => new(
        new Dictionary<BasicAttribute, BasicOption>(option.Basic),
        new Dictionary<SpecialAttribute, SpecialOption>(option.Special), option.MultiplyFactor);
}
