using BeyondMovement.Modules.Athletes.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BeyondMovement.Modules.Athletes.Persistence;

public sealed class LetterConfiguration : IEntityTypeConfiguration<Letter>
{
    public void Configure(EntityTypeBuilder<Letter> b)
    {
        b.ToTable("Letters", t =>
        {
            // A sealed letter always knows when it was sealed and when it opens; a draft knows neither.
            t.HasCheckConstraint("CK_Letters_SealedConsistency",
                "(\"Status\" = 'Draft' AND \"SealedAtUtc\" IS NULL AND \"OpensAtUtc\" IS NULL) OR " +
                "(\"Status\" = 'Sealed' AND \"SealedAtUtc\" IS NOT NULL AND \"OpensAtUtc\" IS NOT NULL)");
            t.HasCheckConstraint("CK_Letters_Photos", $"cardinality(\"PhotoKeys\") <= {Letter.MaxPhotos}");
        });
        b.HasKey(x => x.Id);

        b.Property(x => x.Body).IsRequired().HasMaxLength(Letter.MaxBodyLength);
        b.Property(x => x.PhotoKeys).IsRequired();
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.Version).IsRowVersion();

        // One letter per athlete per year.
        b.HasIndex(x => new { x.AthleteUserId, x.Year }).IsUnique();
        b.HasIndex(x => new { x.CoachId, x.Year });
    }
}
