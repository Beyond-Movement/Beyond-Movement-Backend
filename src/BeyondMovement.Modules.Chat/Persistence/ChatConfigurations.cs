using BeyondMovement.Modules.Chat.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BeyondMovement.Modules.Chat.Persistence;

public interface IChatDbContext
{
    DbSet<Conversation> Conversations { get; }
    DbSet<ChatMessage> ChatMessages { get; }
    DbSet<ChatAttachment> ChatAttachments { get; }

    Task<int> SaveChangesAsync(CancellationToken ct = default);
}

public sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> b)
    {
        b.ToTable("Conversations", t =>
        {
            t.HasCheckConstraint("CK_Conversations_UnreadNotNegative",
                "\"AdminUnreadCount\" >= 0 AND \"AthleteUnreadCount\" >= 0");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.LastMessagePreview).HasMaxLength(Conversation.MaxPreviewLength);
        b.Property(x => x.LastMessageFrom).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.Version).IsRowVersion();

        // BR-16: exactly one conversation per athlete.
        b.HasIndex(x => x.AthleteUserId).IsUnique();

        // The Admin's list: their conversations, most recent first.
        b.HasIndex(x => new { x.CoachId, x.LastMessageAtUtc });
    }
}

public sealed class ChatMessageConfiguration : IEntityTypeConfiguration<ChatMessage>
{
    public void Configure(EntityTypeBuilder<ChatMessage> b)
    {
        b.ToTable("ChatMessages", t =>
        {
            // A text message has text and nothing else; a voice note or photo has an attachment
            // and no text. Enforced here as well as in code, because code eventually has a bug.
            t.HasCheckConstraint("CK_ChatMessages_Shape",
                "(\"Kind\" = 'Text' AND \"Text\" IS NOT NULL AND \"AttachmentId\" IS NULL) OR " +
                "(\"Kind\" <> 'Text' AND \"Text\" IS NULL AND \"AttachmentId\" IS NOT NULL)");
        });
        b.HasKey(x => x.Id);
        // Npgsql makes a value-generated integer an identity column; the database numbers messages.
        b.Property(x => x.Sequence).ValueGeneratedOnAdd();
        b.Property(x => x.SenderRole).HasConversion<string>().HasMaxLength(20).IsRequired();
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20).IsRequired();
        b.Property(x => x.Text).HasMaxLength(ChatMessage.MaxTextLength);

        // A retried send returns the stored message instead of storing it twice.
        b.HasIndex(x => new { x.ConversationId, x.ClientMessageId }).IsUnique();

        // History pages and polling both walk one conversation by sequence.
        b.HasIndex(x => new { x.ConversationId, x.Sequence }).IsUnique();

        // An attachment is sent in exactly one message.
        b.HasIndex(x => x.AttachmentId).IsUnique().HasFilter("\"AttachmentId\" IS NOT NULL");

        b.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
        // NO ACTION rather than RESTRICT: deleting a conversation cascades to both its messages and
        // its attachments in one statement, and NO ACTION is checked at the end of that statement,
        // after both are gone. RESTRICT would refuse it halfway through.
        b.HasOne<ChatAttachment>().WithMany().HasForeignKey(x => x.AttachmentId).OnDelete(DeleteBehavior.NoAction);
    }
}

public sealed class ChatAttachmentConfiguration : IEntityTypeConfiguration<ChatAttachment>
{
    public void Configure(EntityTypeBuilder<ChatAttachment> b)
    {
        b.ToTable("ChatAttachments", t =>
        {
            t.HasCheckConstraint("CK_ChatAttachments_Voice",
                "\"Kind\" <> 'Voice' OR \"Status\" <> 'Committed' OR " +
                $"(\"DurationMs\" > 0 AND \"DurationMs\" <= {ChatAttachment.MaxVoiceDurationMs})");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20).IsRequired();
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        b.Property(x => x.ContentType).HasMaxLength(50).IsRequired();
        b.Property(x => x.StorageKey).HasMaxLength(ChatAttachment.MaxStorageKeyLength).IsRequired();
        b.Property(x => x.Version).IsRowVersion();
        b.HasIndex(x => x.StorageKey).IsUnique();

        // The cleanup job finds abandoned uploads and rows being deleted.
        b.HasIndex(x => new { x.Status, x.UploadExpiresAtUtc });

        b.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
    }
}
