using BoardGameCafe.Web.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BoardGameCafe.Web.Infrastructure.Persistence.Configurations;

public class EmailOutboxMessageConfiguration : IEntityTypeConfiguration<EmailOutboxMessage>
{
    public void Configure(EntityTypeBuilder<EmailOutboxMessage> builder)
    {
        builder.ToTable("EmailOutboxMessages", t =>
        {
            t.HasCheckConstraint("CK_EmailOutboxMessages_AttemptCount", "[AttemptCount] >= 0");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.DeduplicationKey).HasMaxLength(200).IsRequired();
        builder.Property(x => x.RecipientEmail).HasMaxLength(256).IsRequired();
        builder.Property(x => x.RecipientName).HasMaxLength(200).IsRequired();
        builder.Property(x => x.TemplateKey).HasMaxLength(64).IsRequired();
        builder.Property(x => x.TemplateVersion).IsRequired();
        builder.Property(x => x.TemplateDataJson).IsRequired();
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(24).IsRequired();
        builder.Property(x => x.AttemptCount).HasDefaultValue(0).IsRequired();
        builder.Property(x => x.NextAttemptAt).IsRequired();
        builder.Property(x => x.LockedUntil);
        builder.Property(x => x.ClaimToken);
        builder.Property(x => x.CreatedAt).IsRequired();
        builder.Property(x => x.UpdatedAt).IsRequired();
        builder.Property(x => x.SentAt);
        builder.Property(x => x.ExpiresAt).IsRequired();
        builder.Property(x => x.BrevoMessageId).HasMaxLength(128);
        builder.Property(x => x.LastErrorCode).HasMaxLength(64);
        builder.Property(x => x.LastErrorMessage).HasMaxLength(1000);

        builder.HasIndex(x => x.DeduplicationKey).IsUnique();
        builder.HasIndex(x => new { x.Status, x.NextAttemptAt });
        builder.HasIndex(x => new { x.Status, x.LockedUntil });
        builder.HasIndex(x => x.ReservationId);
        builder.HasIndex(x => x.SentAt);
    }
}
