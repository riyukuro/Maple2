using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

// One row per character and window: a paid merge or change of attributes that waits for the player's choice, or the
// card game's paid picks (Maple2.Model.Game.PendingItemResult.Picks says what its columns hold). The row goes
// with the character. ItemUid is no foreign key: the item may be gone, and the window then says so.
internal class PendingItemResult {
    public long CharacterId { get; set; }
    public PendingItemKind Kind { get; set; }
    public long ItemUid { get; set; }
    public int ItemId { get; set; }
    public int Rarity { get; set; }
    public int CrystalId { get; set; }
    public required Dictionary<BasicAttribute, BasicOption> BasicOption { get; set; }
    public required Dictionary<SpecialAttribute, SpecialOption> SpecialOption { get; set; }

    public static void Configure(EntityTypeBuilder<PendingItemResult> builder) {
        builder.ToTable("pending-item-result");
        builder.HasKey(result => new { result.CharacterId, result.Kind });
        builder.HasOne<Character>()
            .WithMany()
            .HasForeignKey(result => result.CharacterId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Property(result => result.BasicOption).HasJsonConversion().IsRequired();
        builder.Property(result => result.SpecialOption).HasJsonConversion().IsRequired();
    }
}
