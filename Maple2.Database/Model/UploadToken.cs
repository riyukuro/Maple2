using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

// The token in the upload address of the account's last login (GameStorage.NewUploadToken): the Web server knows by it
// that an upload comes from a client that logged in to the account the upload names.
internal class UploadToken {
    public long AccountId { get; set; }
    public required string Token { get; set; }

    public static void Configure(EntityTypeBuilder<UploadToken> builder) {
        builder.ToTable("upload-token");
        builder.HasKey(token => token.AccountId);
        builder.Property(token => token.Token).HasMaxLength(32);
        builder.HasOne<Account>()
            .WithMany()
            .HasForeignKey(token => token.AccountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
