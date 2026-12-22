using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

// The last start of a quest that gave its accept reward items: the quest row's owner (character, or account for an
// account quest), the quest's completion count then and the time. It outlives the quest row, which an abandon of a
// quest never completed deletes, so an accept again does not give the items again. Every other removal of the
// row (a daily or epic reset, a new event run) deletes it.
internal class QuestAcceptReward {
    public long OwnerId { get; set; }
    public int QuestId { get; set; }
    public int CompletionCount { get; set; }
    public long GrantTime { get; set; }

    public static void Configure(EntityTypeBuilder<QuestAcceptReward> builder) {
        builder.ToTable("quest-accept-reward");
        builder.HasKey(grant => new { grant.OwnerId, grant.QuestId });
    }
}
