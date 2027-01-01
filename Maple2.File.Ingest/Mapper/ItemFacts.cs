using Maple2.File.Ingest.Helpers;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Mapper;

// What the mappers after the items' take from an item. A field added here has to go into ImportFacts' digest too: it says
// whether those mappers have to run again.
public readonly record struct ItemFacts(bool NotInPlayedClient, int Rank, int? JumpingTargetLevel, (int Id, int WeaponId)? Skill) {
    public static ItemFacts Of(ItemMetadata item) => new(
        item.Property.NotInPlayedClient,
        item.Property.Rank ?? 0,
        EventXmlReader.JumpingTargetLevel(item),
        item.Skill is { } skill ? (skill.Id, skill.WeaponId) : null);
}
