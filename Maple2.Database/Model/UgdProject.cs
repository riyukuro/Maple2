using Maple2.Model.Game;
using Maple2.Model.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

// A design lab project an account keeps (UgdProjectRules): its hand-placed cubes as one blob and its script.
internal class UgdProject {
    public long Id { get; set; }
    public long AccountId { get; set; }
    public required string Name { get; set; }
    public required string Script { get; set; }
    public required byte[] Cubes { get; set; }
    public int CubeCount { get; set; }
    public int ScriptBytes { get; set; }
    public int Version { get; set; }
    public DateTime CreationTime { get; set; }
    public DateTime LastModified { get; set; }

    // The whole project; cubes from a blob that does not decode are none.
    public Maple2.Model.Game.UgdProject ToProject() => new() {
        Id = Id,
        AccountId = AccountId,
        Name = Name,
        Script = Script,
        Cubes = UgdProjectRules.Decode(Cubes) ?? [],
        CubeCount = CubeCount,
        ScriptBytes = ScriptBytes,
        Version = Version,
        CreationTime = CreationTime,
        LastModified = LastModified,
    };

    public static void Configure(EntityTypeBuilder<UgdProject> builder) {
        builder.ToTable("ugd-project");
        builder.HasKey(project => project.Id);
        builder.Property(project => project.Id).ValueGeneratedOnAdd();
        builder.HasIndex(project => project.AccountId);
        builder.Property(project => project.Name).HasMaxLength(UgdProjectRules.MaxNameLength)
            .HasColumnType($"varchar({UgdProjectRules.MaxNameLength})");
        builder.Property(project => project.Script).HasColumnType("text");
        builder.Property(project => project.Cubes).HasColumnType("blob");
        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(project => project.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
