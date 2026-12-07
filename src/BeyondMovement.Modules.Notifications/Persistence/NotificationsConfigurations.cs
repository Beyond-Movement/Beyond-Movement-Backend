using BeyondMovement.Modules.Notifications.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BeyondMovement.Modules.Notifications.Persistence;

public interface INotificationsDbContext
{
    DbSet<Notification> Notifications { get; }
    DbSet<PushSubscription> PushSubscriptions { get; }
    DbSet<NotificationPreference> NotificationPreferences { get; }

    Task<int> SaveChangesAsync(CancellationToken ct = default);
}

public sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> b)
    {
        b.ToTable("Notifications");
        b.HasKey(x => x.Id);

        b.Property(x => x.Type).HasConversion<string>().HasMaxLength(40).IsRequired();
        b.Property(x => x.Title).HasMaxLength(Notification.MaxTitleLength).IsRequired();
        b.Property(x => x.Body).HasMaxLength(Notification.MaxBodyLength).IsRequired();
        b.Property(x => x.Link).HasMaxLength(Notification.MaxLinkLength).IsRequired();
        b.Property(x => x.DedupKey).HasMaxLength(Notification.MaxDedupKeyLength).IsRequired();
        b.Property(x => x.PushStatus).HasConversion<string>().HasMaxLength(20).IsRequired();
        b.Property(x => x.EmailStatus).HasConversion<string>().HasMaxLength(20).IsRequired();
        b.Property(x => x.PushError).HasMaxLength(Notification.MaxErrorLength);
        b.Property(x => x.EmailError).HasMaxLength(Notification.MaxErrorLength);
        b.Property(x => x.Version).IsRowVersion();
        b.Ignore(x => x.IsRead);
        b.Ignore(x => x.DeliveryFinished);

        // The same event reaches each recipient once, however many times it is raised.
        b.HasIndex(x => new { x.RecipientUserId, x.DedupKey }).IsUnique();

        // The Centre: a user's visible notifications, newest first.
        b.HasIndex(x => new { x.RecipientUserId, x.CreatedAtUtc })
            .HasFilter("\"ClearedAtUtc\" IS NULL");

        // The badge: a user's unread count, read on every app resume.
        b.HasIndex(x => x.RecipientUserId)
            .HasDatabaseName("IX_Notifications_Unread")
            .HasFilter("\"ReadAtUtc\" IS NULL AND \"ClearedAtUtc\" IS NULL");

        // Chat notifications are cleared by conversation when the thread is opened.
        b.HasIndex(x => new { x.RecipientUserId, x.SubjectId });
    }
}

public sealed class PushSubscriptionConfiguration : IEntityTypeConfiguration<PushSubscription>
{
    public void Configure(EntityTypeBuilder<PushSubscription> b)
    {
        b.ToTable("PushSubscriptions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Endpoint).HasMaxLength(PushSubscription.MaxEndpointLength).IsRequired();
        b.Property(x => x.P256dh).HasMaxLength(PushSubscription.MaxKeyLength).IsRequired();
        b.Property(x => x.Auth).HasMaxLength(PushSubscription.MaxKeyLength).IsRequired();
        b.Property(x => x.UserAgent).HasMaxLength(PushSubscription.MaxUserAgentLength);

        // One row per browser, whoever is signed in on it.
        b.HasIndex(x => x.Endpoint).IsUnique();
        b.HasIndex(x => x.UserId);
    }
}

public sealed class NotificationPreferenceConfiguration : IEntityTypeConfiguration<NotificationPreference>
{
    public void Configure(EntityTypeBuilder<NotificationPreference> b)
    {
        b.ToTable("NotificationPreferences");
        b.HasKey(x => x.UserId);
    }
}
