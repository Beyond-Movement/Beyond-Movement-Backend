using BeyondMovement.Modules.Athletes.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BeyondMovement.Modules.Athletes.Persistence;

public sealed class AnnouncementConfiguration : IEntityTypeConfiguration<Announcement>
{
    public void Configure(EntityTypeBuilder<Announcement> b)
    {
        b.ToTable("Announcements");
        b.HasKey(x => x.Id);

        b.Property(x => x.Text).IsRequired().HasMaxLength(Announcement.MaxTextLength);

        // The athlete's read is "this coach's announcements that have not expired".
        b.HasIndex(x => new { x.CoachId, x.ExpiresAtUtc });
    }
}
