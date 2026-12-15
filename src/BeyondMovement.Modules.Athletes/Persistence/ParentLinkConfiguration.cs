using BeyondMovement.Modules.Athletes.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BeyondMovement.Modules.Athletes.Persistence;

public sealed class ParentLinkConfiguration : IEntityTypeConfiguration<ParentLink>
{
    public void Configure(EntityTypeBuilder<ParentLink> b)
    {
        b.ToTable("ParentLinks");
        b.HasKey(x => x.Id);

        // One link per parent and child; the athlete's profile going takes its links with it.
        b.HasIndex(x => new { x.ParentUserId, x.AthleteProfileId }).IsUnique();
        b.HasIndex(x => x.AthleteProfileId);
        b.HasOne<AthleteProfile>().WithMany().HasForeignKey(x => x.AthleteProfileId).OnDelete(DeleteBehavior.Cascade);
    }
}
