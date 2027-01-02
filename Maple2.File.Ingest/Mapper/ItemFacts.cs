using Maple2.File.Ingest.Helpers;
using Maple2.Model.Metadata;
using Maple2.Tools;

namespace Maple2.File.Ingest.Mapper;

// What the mappers after the items' take from an item. A field added here has to go into ImportFacts' digest too: it says
// whether those mappers have to run again.
public readonly record struct ItemFacts(bool NotInPlayedClient, int Rank, int? JumpingTargetLevel, (int Id, int WeaponId)? Skill) {
    public static ItemFacts Of(ItemMetadata item) => new(
        item.Property.NotInPlayedClient,
        item.Property.Rank ?? 0,
        EventXmlReader.JumpingTargetLevel(item),
        item.Skill is { } skill ? (skill.Id, skill.WeaponId) : null);

    // The rank the client has for the item as a gift: 0 when it can not show it, which is an item it does not have, and for
    // the Korean client an item without a rank too (it takes a gift's rank from its item data and asserts on 0,
    // ItemGift::vfunc_o18_1, commonfiles/itemgift.cpp:32). The global client has no such lookup, it shows a gift with the rank
    // sent, and its item data names a rank for no item: there every item it has counts.
    public int GiftRank => GiftRankFor(ClientVersion.IsGms2);

    public int GiftRankFor(bool gms2) => NotInPlayedClient ? 0 : gms2 ? Math.Max(Rank, 1) : Rank;
}
