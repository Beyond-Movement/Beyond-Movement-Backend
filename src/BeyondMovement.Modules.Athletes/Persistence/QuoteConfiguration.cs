using BeyondMovement.Modules.Athletes.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BeyondMovement.Modules.Athletes.Persistence;

public sealed class QuoteConfiguration : IEntityTypeConfiguration<Quote>
{
    public void Configure(EntityTypeBuilder<Quote> b)
    {
        b.ToTable("Quotes");
        b.HasKey(x => x.Id);

        b.Property(x => x.Text).IsRequired().HasMaxLength(Quote.MaxTextLength);
        b.Property(x => x.Author).HasMaxLength(Quote.MaxAuthorLength);
        b.Property(x => x.Answer).HasMaxLength(Quote.MaxAnswerLength);

        // Every read is "this coach's quotes", often narrowed to one day.
        b.HasIndex(x => new { x.CoachId, x.ShowOn });
    }
}
