using Maple2.Model.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

// A published design lab project (UgdPublishRules): one row per account and source project, holding its latest
// version's snapshot (script and cube blob as UgdProject keeps them). A withdrawn entry keeps its row (its publish
// time, reports and hidden flag) without the payload and is listed nowhere.
internal class UgdPublished {
    public long Id { get; set; }
    public long AccountId { get; set; }
    public long ProjectId { get; set; }
    public required string AuthorName { get; set; }
    public required string Name { get; set; }
    public required string Description { get; set; }
    public required string Script { get; set; }
    public required byte[] Cubes { get; set; }
    public int CubeCount { get; set; }
    public int ScriptBytes { get; set; }
    public int Version { get; set; }
    public int RatingCount { get; set; }
    public int RatingSum { get; set; }
    public int Clears { get; set; }
    public bool Hidden { get; set; }
    public bool Withdrawn { get; set; }
    public DateTime PublishTime { get; set; }
    public DateTime CreationTime { get; set; }

    public static void Configure(EntityTypeBuilder<UgdPublished> builder) {
        builder.ToTable("ugd-published");
        builder.HasKey(entry => entry.Id);
        builder.Property(entry => entry.Id).ValueGeneratedOnAdd();
        builder.HasIndex(entry => new { entry.AccountId, entry.ProjectId }).IsUnique();
        builder.HasIndex(entry => entry.PublishTime);
        builder.Property(entry => entry.AuthorName).HasMaxLength(64).HasColumnType("varchar(64)");
        builder.Property(entry => entry.Name).HasMaxLength(UgdProjectRules.MaxNameLength)
            .HasColumnType($"varchar({UgdProjectRules.MaxNameLength})");
        builder.Property(entry => entry.Description).HasMaxLength(UgdPublishRules.MaxDescriptionLength)
            .HasColumnType($"varchar({UgdPublishRules.MaxDescriptionLength})");
        builder.Property(entry => entry.Script).HasColumnType("text");
        builder.Property(entry => entry.Cubes).HasColumnType("blob");
        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(entry => entry.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

// A character's clear of a published version and its score (0 until it rates): the row a clear makes is what lets the
// character rate that version, once.
internal class UgdRating {
    public long PublishedId { get; set; }
    public int Version { get; set; }
    public long CharacterId { get; set; }
    public long AccountId { get; set; }
    public byte Score { get; set; }
    public DateTime ClearTime { get; set; }
    public DateTime? RateTime { get; set; }

    public static void Configure(EntityTypeBuilder<UgdRating> builder) {
        builder.ToTable("ugd-rating");
        builder.HasKey(rating => new { rating.PublishedId, rating.Version, rating.CharacterId });
        builder.HasIndex(rating => rating.CharacterId);
        builder.HasOne<UgdPublished>()
            .WithMany()
            .HasForeignKey(rating => rating.PublishedId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Character>()
            .WithMany()
            .HasForeignKey(rating => rating.CharacterId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

// An account's report of a published entry (one per account and entry, over every version). Reviewed: a GM unhid
// the entry after it, so it no longer counts toward hiding.
internal class UgdReport {
    public long PublishedId { get; set; }
    public long AccountId { get; set; }
    public long CharacterId { get; set; }
    public byte Reason { get; set; }
    public bool Reviewed { get; set; }
    public DateTime Time { get; set; }

    public static void Configure(EntityTypeBuilder<UgdReport> builder) {
        builder.ToTable("ugd-report");
        builder.HasKey(report => new { report.PublishedId, report.AccountId });
        builder.HasOne<UgdPublished>()
            .WithMany()
            .HasForeignKey(report => report.PublishedId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(report => report.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
