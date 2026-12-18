using BeyondMovement.Modules.Athletes.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BeyondMovement.Modules.Athletes.Persistence;

public sealed class PointsEntryConfiguration : IEntityTypeConfiguration<PointsEntry>
{
    public void Configure(EntityTypeBuilder<PointsEntry> b)
    {
        b.ToTable("PointsEntries", t => t.HasCheckConstraint("CK_PointsEntries_Positive", "\"Points\" > 0"));
        b.HasKey(x => x.Id);

        b.Property(x => x.Reason).HasConversion<string>().HasMaxLength(32);
        b.Property(x => x.SourceKey).IsRequired().HasMaxLength(PointsEntry.MaxSourceKeyLength);
        b.Property(x => x.Note).HasMaxLength(PointsEntry.MaxNoteLength);

        // The same thing never pays twice, whatever retries or races happen.
        b.HasIndex(x => new { x.AthleteUserId, x.SourceKey }).IsUnique();
        b.HasIndex(x => new { x.AthleteUserId, x.CreatedAtUtc });
    }
}

public sealed class TodayReplyConfiguration : IEntityTypeConfiguration<TodayReply>
{
    public void Configure(EntityTypeBuilder<TodayReply> b)
    {
        b.ToTable("TodayReplies");
        b.HasKey(x => x.Id);

        b.Property(x => x.TodayText).IsRequired().HasMaxLength(Quote.MaxTextLength);
        b.Property(x => x.Text).IsRequired().HasMaxLength(TodayReply.MaxTextLength);

        // One reply per athlete per day.
        b.HasIndex(x => new { x.AthleteUserId, x.Date }).IsUnique();
        b.HasIndex(x => new { x.CoachId, x.Date });
    }
}

public sealed class ShopItemConfiguration : IEntityTypeConfiguration<ShopItem>
{
    public void Configure(EntityTypeBuilder<ShopItem> b)
    {
        b.ToTable("ShopItems", t => t.HasCheckConstraint("CK_ShopItems_Points", "\"Points\" > 0"));
        b.HasKey(x => x.Id);

        b.Property(x => x.Name).IsRequired().HasMaxLength(ShopItem.MaxNameLength);
        b.Property(x => x.Description).HasMaxLength(ShopItem.MaxDescriptionLength);
        b.Property(x => x.ImageKey).HasMaxLength(200);

        b.HasIndex(x => x.CoachId);
    }
}
