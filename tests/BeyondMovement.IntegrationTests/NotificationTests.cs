using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Infrastructure.Push;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// The Notifications Centre, preferences, device registration, delivery by push and email, and the
/// events that raise notifications: purchases, payments, packages running out, and session
/// bookings, changes and reminders. Push and email are fakes; everything else is real.
/// </summary>
public sealed class NotificationTests(MessagingApiFactory factory) : IClassFixture<MessagingApiFactory>
{
    // ================================================================ the Centre

    [Fact]
    public async Task The_centre_pages_newest_first_and_read_clear_and_badges_agree()
    {
        var userId = await factory.UserIdAsync(MessagingApiFactory.Casey);
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);

        for (var i = 0; i < 5; i++)
            await PublishAsync(new NotificationDraft(userId, NotificationType.PaymentReminder, $"Reminder {i}", "Body",
                "/athlete/buy", null, $"centre-test:{i}"));

        var first = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/notifications?limit=3");
        var titles = Titles(first);
        Assert.Equal(["Reminder 4", "Reminder 3", "Reminder 2"], titles);
        Assert.Equal(5, first.GetProperty("unreadCount").GetInt32());

        var cursor = first.GetProperty("nextCursor").GetString();
        var second = await athlete.GetFromJsonAsync<JsonElement>($"/api/v1/notifications?limit=3&before={cursor}");
        Assert.Equal(["Reminder 1", "Reminder 0"], Titles(second));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);

        var one = first.GetProperty("items")[0].GetProperty("id").GetGuid();
        var read = await athlete.PostAsync($"/api/v1/notifications/{one}/read", null);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(4, (await Badges(athlete)).GetProperty("unreadNotifications").GetInt32());

        await athlete.PostAsync("/api/v1/notifications/read-all", null);
        Assert.Equal(0, (await Badges(athlete)).GetProperty("unreadNotifications").GetInt32());

        await athlete.PostAsync("/api/v1/notifications/clear", null);
        var cleared = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/notifications");
        Assert.Empty(cleared.GetProperty("items").EnumerateArray());

        // Cleared is hidden, not forgotten: the same event does not come back.
        await PublishAsync(new NotificationDraft(userId, NotificationType.PaymentReminder, "Reminder 0", "Body",
            "/athlete/buy", null, "centre-test:0"));
        Assert.Empty((await athlete.GetFromJsonAsync<JsonElement>("/api/v1/notifications")).GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.BadRequest, (await athlete.GetAsync("/api/v1/notifications?before=garbage")).StatusCode);
    }

    [Fact]
    public async Task Another_users_notification_is_not_found()
    {
        var caseyId = await factory.UserIdAsync(MessagingApiFactory.Casey);
        var drew = await factory.AthleteAsync(MessagingApiFactory.Drew);

        await PublishAsync(new NotificationDraft(caseyId, NotificationType.PaymentReminder, "Private", "Body",
            "/athlete/buy", null, "private-test"));

        using var db = factory.Db();
        var id = await db.Context.Notifications.Where(x => x.DedupKey == "private-test").Select(x => x.Id).SingleAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await drew.PostAsync($"/api/v1/notifications/{id}/read", null)).StatusCode);
    }

    [Fact]
    public async Task The_same_event_raised_twice_at_once_is_stored_once()
    {
        var userId = await factory.UserIdAsync(MessagingApiFactory.Drew);
        var draft = new NotificationDraft(userId, NotificationType.SessionBooked, "Booked", "Body", "/athlete", null, "race-test");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PublishAsync(draft)));

        using var db = factory.Db();
        Assert.Equal(1, await db.Context.Notifications.CountAsync(x => x.RecipientUserId == userId && x.DedupKey == "race-test"));
    }

    // ========================================================== preferences

    [Fact]
    public async Task Preferences_default_on_and_switching_channels_off_skips_them()
    {
        var userId = await factory.UserIdAsync(MessagingApiFactory.Ellis);
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Ellis);
        var endpoint = FakeWebPushSender.NewEndpoint();
        await SubscribeAsync(athlete, endpoint);

        var defaults = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/notifications/preferences");
        Assert.True(defaults.GetProperty("pushEnabled").GetBoolean());
        Assert.True(defaults.GetProperty("emailEnabled").GetBoolean());
        Assert.True(defaults.GetProperty("sessionRemindersEnabled").GetBoolean());

        var put = await athlete.PutAsJsonAsync("/api/v1/notifications/preferences",
            new { pushEnabled = false, emailEnabled = false, sessionRemindersEnabled = true });
        Assert.False((await put.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pushEnabled").GetBoolean());

        await PublishAsync(new NotificationDraft(userId, NotificationType.PaymentReminder, "Quiet", "Body",
            "/athlete/buy", null, "prefs-test"));

        using (var db = factory.Db())
        {
            var row = await db.Context.Notifications.SingleAsync(x => x.RecipientUserId == userId && x.DedupKey == "prefs-test");
            Assert.Equal(DeliveryStatus.Skipped, row.PushStatus);
            Assert.Equal(DeliveryStatus.Skipped, row.EmailStatus);
        }

        Assert.Empty(factory.Push.SentTo(endpoint));

        // ...but it is still in the Centre.
        Assert.Contains("Quiet", Titles(await athlete.GetFromJsonAsync<JsonElement>("/api/v1/notifications")));

        await athlete.PutAsJsonAsync("/api/v1/notifications/preferences",
            new { pushEnabled = true, emailEnabled = true, sessionRemindersEnabled = true });
    }

    // =================================================================== devices

    [Fact]
    public async Task A_device_belongs_to_whoever_last_signed_in_on_it()
    {
        var casey = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var drew = await factory.AthleteAsync(MessagingApiFactory.Drew);
        var drewId = await factory.UserIdAsync(MessagingApiFactory.Drew);
        var endpoint = FakeWebPushSender.NewEndpoint();

        await SubscribeAsync(casey, endpoint);
        await SubscribeAsync(drew, endpoint);

        using (var db = factory.Db())
            Assert.Equal(drewId, (await db.Context.PushSubscriptions.SingleAsync(x => x.Endpoint == endpoint)).UserId);

        // Casey signing out cannot unsubscribe a phone that is now Drew's.
        await casey.PostAsJsonAsync("/api/v1/notifications/push/unsubscribe", new { endpoint });
        using (var db = factory.Db())
            Assert.True(await db.Context.PushSubscriptions.AnyAsync(x => x.Endpoint == endpoint));

        await drew.PostAsJsonAsync("/api/v1/notifications/push/unsubscribe", new { endpoint });
        using (var db = factory.Db())
            Assert.False(await db.Context.PushSubscriptions.AnyAsync(x => x.Endpoint == endpoint));
    }

    [Theory]
    [InlineData("http://push.test/insecure")]
    [InlineData("not a url")]
    [InlineData("")]
    public async Task Only_an_https_browser_subscription_is_accepted(string endpoint)
    {
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);

        var response = await athlete.PutAsJsonAsync("/api/v1/notifications/push/subscription",
            new { endpoint, keys = new { p256dh = "key", auth = "auth" } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("PUSH_SUBSCRIPTION_INVALID", await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task The_public_key_is_served_only_when_push_is_configured()
    {
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);

        var key = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/notifications/push/public-key");
        Assert.Equal("BTestPublicKey", key.GetProperty("publicKey").GetString());

        factory.Push.IsConfigured = false;
        try
        {
            var off = await athlete.GetAsync("/api/v1/notifications/push/public-key");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, off.StatusCode);
            Assert.Equal("PUSH_UNAVAILABLE", await ErrorCodeAsync(off));
        }
        finally
        {
            factory.Push.IsConfigured = true;
        }
    }

    // ================================================================== delivery

    [Fact]
    public async Task An_expired_device_is_forgotten_and_an_unreachable_one_is_retried()
    {
        var userId = await factory.UserIdAsync(MessagingApiFactory.Finley);
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Finley);
        var gone = FakeWebPushSender.NewEndpoint();
        var flaky = FakeWebPushSender.NewEndpoint();
        await SubscribeAsync(athlete, gone);
        await SubscribeAsync(athlete, flaky);
        factory.Push.Answer(gone, PushOutcome.SubscriptionExpired);
        factory.Push.Answer(flaky, PushOutcome.TransientFailure);

        var id = await StoreAsync(userId, NotificationType.SessionBooked, "delivery-test");

        // A Hangfire attempt that leaves a channel pending throws, which is what schedules the retry.
        using (var db = factory.Db())
            await Assert.ThrowsAsync<NotificationDeliveryPendingException>(
                () => db.Get<NotificationDeliveryJob>().DeliverAsync(id, CancellationToken.None));

        using (var db = factory.Db())
        {
            Assert.False(await db.Context.PushSubscriptions.AnyAsync(x => x.Endpoint == gone));
            var row = await db.Context.Notifications.SingleAsync(x => x.Id == id);
            Assert.Equal(DeliveryStatus.Pending, row.PushStatus);
            Assert.Equal(1, row.PushAttempts);
        }

        // The device comes back; the retry delivers and does not repeat anything already done.
        factory.Push.Answer(flaky, PushOutcome.Delivered);
        using (var db = factory.Db())
            await db.Get<NotificationDeliveryJob>().DeliverAsync(id, CancellationToken.None);

        using (var db = factory.Db())
        {
            var row = await db.Context.Notifications.SingleAsync(x => x.Id == id);
            Assert.Equal(DeliveryStatus.Sent, row.PushStatus);
            Assert.Equal(DeliveryStatus.Skipped, row.EmailStatus);   // a booking is not an email type
        }
        Assert.Single(factory.Push.SentTo(flaky));
    }

    [Fact]
    public async Task Push_gives_up_after_three_unreachable_attempts_but_the_notification_stays()
    {
        var userId = await factory.UserIdAsync(MessagingApiFactory.Gray);
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Gray);
        var flaky = FakeWebPushSender.NewEndpoint();
        await SubscribeAsync(athlete, flaky);
        factory.Push.Answer(flaky, PushOutcome.TransientFailure);

        var id = await StoreAsync(userId, NotificationType.SessionBooked, "give-up-test");

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var db = factory.Db();
            try { await db.Get<NotificationDeliveryJob>().DeliverAsync(id, CancellationToken.None); }
            catch (NotificationDeliveryPendingException) { }
        }

        using (var db = factory.Db())
        {
            var row = await db.Context.Notifications.SingleAsync(x => x.Id == id);
            Assert.Equal(DeliveryStatus.Failed, row.PushStatus);
            Assert.Equal(3, row.PushAttempts);
        }

        Assert.Contains("Test", Titles(await athlete.GetFromJsonAsync<JsonElement>("/api/v1/notifications")));
        factory.Push.Answer(flaky, PushOutcome.Delivered);
    }

    // ============================================================ purchases

    [Fact]
    public async Task Choosing_a_package_tells_the_coach_and_paying_tells_the_athlete_by_push_and_email()
    {
        var admin = await factory.AdminAsync();
        var adminId = await factory.AdminIdAsync();
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Drew);
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Drew);
        var outbox = factory.Get<TestEmailOutbox>();

        var optionId = await OptionAsync(admin, "Momentum", 4, 250_000);
        var chosen = await athlete.PostAsJsonAsync("/api/v1/me/purchases", new { packageOptionId = optionId });
        Assert.Equal(HttpStatusCode.Created, chosen.StatusCode);
        var purchaseId = (await chosen.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using (var db = factory.Db())
        {
            var requested = await db.Context.Notifications.SingleAsync(x =>
                x.RecipientUserId == adminId && x.Type == NotificationType.PurchaseRequested && x.SubjectId == purchaseId);
            Assert.Equal("Drew Message chose Momentum (EGP 2,500). Confirm it once the InstaPay payment arrives.", requested.Body);
            Assert.Equal("/admin/profile/payments", requested.Link);
            Assert.Equal(DeliveryStatus.Sent, requested.EmailStatus);
        }
        Assert.Contains(outbox.Messages, m => m.To == ApiFactory.AdminEmail && m.Subject == "New package purchase");

        // A reminder, twice in one day, notifies once.
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/api/v1/purchases/{purchaseId}/remind", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync($"/api/v1/purchases/{purchaseId}/remind", null)).StatusCode);

        var paid = await admin.PostAsync($"/api/v1/purchases/{purchaseId}/mark-paid", null);
        Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        await admin.PostAsync($"/api/v1/purchases/{purchaseId}/mark-paid", null);   // idempotent retry

        using (var db = factory.Db())
        {
            Assert.Equal(1, await db.Context.Notifications.CountAsync(x =>
                x.RecipientUserId == athleteId && x.Type == NotificationType.PaymentReminder && x.SubjectId == purchaseId));

            var confirmed = await db.Context.Notifications.SingleAsync(x =>
                x.RecipientUserId == athleteId && x.Type == NotificationType.PaymentConfirmed);
            Assert.Equal("Your Momentum package is active — 4 sessions. Book your next one any time.", confirmed.Body);
        }
        Assert.Contains(outbox.Messages, m => m.To == MessagingApiFactory.Drew && m.Subject == "Payment confirmed"
            && m.TextBody.Contains("Profile > Notifications"));

        var late = await admin.PostAsync($"/api/v1/purchases/{purchaseId}/remind", null);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
    }

    [Fact]
    public async Task Using_up_a_package_warns_at_one_left_and_asks_for_renewal_at_none()
    {
        var admin = await factory.AdminAsync();
        var adminId = await factory.AdminIdAsync();
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Ellis);
        var profileId = await factory.ProfileIdAsync(MessagingApiFactory.Ellis);

        var optionId = await OptionAsync(admin, "Duo", 2, 100_000);
        (await admin.PostAsJsonAsync($"/api/v1/athletes/{athleteId}/packages", new { packageOptionId = optionId }))
            .EnsureSuccessStatusCode();

        for (var i = 0; i < 2; i++)
        {
            var observation = await admin.PostAsJsonAsync("/api/v1/sessions/observations", new
            {
                athleteProfileId = profileId,
                startUtc = new DateTime(2026, 3, 2 + i, 9, 0, 0, DateTimeKind.Utc),
                endUtc = new DateTime(2026, 3, 2 + i, 10, 30, 0, DateTimeKind.Utc),
                locationOrPlatform = "Club",
                deductSession = true
            });
            var sessionId = (await observation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var attended = await admin.PostAsJsonAsync($"/api/v1/sessions/{sessionId}/attend", new { outcome = "Attended" });
            Assert.Equal(HttpStatusCode.OK, attended.StatusCode);
        }

        using var db = factory.Db();
        var forAthlete = await db.Context.Notifications.Where(x => x.RecipientUserId == athleteId)
            .Select(x => x.Type).ToListAsync();
        Assert.Contains(NotificationType.OneSessionRemaining, forAthlete);
        Assert.Contains(NotificationType.PackageDepleted, forAthlete);

        var forCoach = await db.Context.Notifications.SingleAsync(x =>
            x.RecipientUserId == adminId && x.Type == NotificationType.PackageDepleted && x.Link == $"/admin/athletes/{athleteId}");
        Assert.Equal("Package completed", forCoach.Title);
    }

    // ================================================================ sessions

    [Fact]
    public async Task Booking_changes_tell_the_other_side_and_never_the_person_who_made_them()
    {
        var adminId = await factory.AdminIdAsync();
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Finley);
        var profileId = await factory.ProfileIdAsync(MessagingApiFactory.Finley);
        var now = DateTime.UtcNow;

        Guid booked, cancelled, stale, past;
        using (var db = factory.Db())
        {
            booked = AddSession(db, adminId, profileId, now.AddDays(3), now);
            cancelled = AddSession(db, adminId, profileId, now.AddDays(4), now);
            stale = AddSession(db, adminId, profileId, now.AddDays(5), now);
            past = AddSession(db, adminId, profileId, now.AddHours(-2), now);

            // The athlete booked through the app; a cancellation came in from Calendly.
            db.Context.SchedulingChanges.Add(SchedulingChange.Record(booked, SchedulingChangeType.Booked, "a", now, athleteId));
            db.Context.SchedulingChanges.Add(SchedulingChange.Record(cancelled, SchedulingChangeType.Cancelled, "b", now));
            db.Context.SchedulingChanges.Add(SchedulingChange.Record(stale, SchedulingChangeType.Booked, "c", now.AddDays(-1)));
            db.Context.SchedulingChanges.Add(SchedulingChange.Record(past, SchedulingChangeType.Booked, "d", now));
            await db.Context.SaveChangesAsync();
        }

        using (var db = factory.Db()) await db.Get<SchedulingChangeNotificationJob>().RunAsync(CancellationToken.None);
        using (var db = factory.Db()) await db.Get<SchedulingChangeNotificationJob>().RunAsync(CancellationToken.None);

        using (var db = factory.Db())
        {
            var rows = await db.Context.Notifications.Where(x => x.SubjectId == booked || x.SubjectId == cancelled
                || x.SubjectId == stale || x.SubjectId == past).ToListAsync();

            var bookedRow = Assert.Single(rows, x => x.SubjectId == booked);
            Assert.Equal(adminId, bookedRow.RecipientUserId);
            Assert.Equal("New session booked", bookedRow.Title);
            Assert.StartsWith("Finley Message booked an online session for ", bookedRow.Body);
            Assert.Equal($"/admin/schedule/{booked}", bookedRow.Link);

            var cancelledRows = rows.Where(x => x.SubjectId == cancelled).ToList();
            Assert.Equal(2, cancelledRows.Count);
            Assert.Contains(cancelledRows, x => x.RecipientUserId == athleteId && x.Link == $"/athlete/sessions/{cancelled}");

            Assert.DoesNotContain(rows, x => x.SubjectId == stale || x.SubjectId == past);
            Assert.False(await db.Context.SchedulingChanges.AnyAsync(x => x.PublishedAtUtc == null));
        }
    }

    [Fact]
    public async Task Reminders_go_once_a_day_and_an_hour_ahead_to_those_who_want_them()
    {
        var adminId = await factory.AdminIdAsync();
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Gray);
        var profileId = await factory.ProfileIdAsync(MessagingApiFactory.Gray);
        var gray = await factory.AthleteAsync(MessagingApiFactory.Gray);
        var now = DateTime.UtcNow;

        Guid tomorrow, soon, justBooked;
        using (var db = factory.Db())
        {
            tomorrow = AddSession(db, adminId, profileId, now.AddHours(23), now.AddDays(-3));
            soon = AddSession(db, adminId, profileId, now.AddMinutes(50), now.AddDays(-3));
            justBooked = AddSession(db, adminId, profileId, now.AddHours(20), now.AddHours(-1));
            await db.Context.SaveChangesAsync();
        }

        using (var db = factory.Db()) await db.Get<SessionReminderJob>().RunAsync(CancellationToken.None);
        using (var db = factory.Db()) await db.Get<SessionReminderJob>().RunAsync(CancellationToken.None);

        using (var db = factory.Db())
        {
            var reminders = await db.Context.Notifications
                .Where(x => x.Type == NotificationType.SessionReminder
                            && (x.SubjectId == tomorrow || x.SubjectId == soon || x.SubjectId == justBooked))
                .ToListAsync();

            Assert.Equal(2, reminders.Count(x => x.SubjectId == tomorrow));
            Assert.Equal(2, reminders.Count(x => x.SubjectId == soon));
            Assert.Contains(reminders, x => x.SubjectId == soon && x.Title == "Session in an hour" && x.RecipientUserId == athleteId);
            Assert.DoesNotContain(reminders, x => x.SubjectId == justBooked);
        }

        // Someone who switched reminders off gets none — not even in the Centre.
        await gray.PutAsJsonAsync("/api/v1/notifications/preferences",
            new { pushEnabled = true, emailEnabled = true, sessionRemindersEnabled = false });

        Guid later;
        using (var db = factory.Db())
        {
            later = AddSession(db, adminId, profileId, now.AddHours(22), now.AddDays(-3));
            await db.Context.SaveChangesAsync();
        }
        using (var db = factory.Db()) await db.Get<SessionReminderJob>().RunAsync(CancellationToken.None);

        using (var db = factory.Db())
        {
            var reminders = await db.Context.Notifications.Where(x => x.SubjectId == later).ToListAsync();
            var only = Assert.Single(reminders);
            Assert.Equal(adminId, only.RecipientUserId);
        }
    }

    [Fact]
    public async Task A_session_moved_to_within_the_hour_gets_no_extra_reminder()
    {
        var adminId = await factory.AdminIdAsync();
        var profileId = await factory.ProfileIdAsync(MessagingApiFactory.Casey);
        var now = DateTime.UtcNow;

        Guid moved;
        using (var db = factory.Db())
        {
            // Booked days ago, moved five minutes ago to start in 50 minutes.
            moved = AddSession(db, adminId, profileId, now.AddMinutes(50), now.AddDays(-5));
            var change = SchedulingChange.Record(moved, SchedulingChangeType.Rescheduled, "moved", now.AddMinutes(-5));
            change.MarkPublished(now);
            db.Context.SchedulingChanges.Add(change);
            await db.Context.SaveChangesAsync();
        }

        using (var db = factory.Db()) await db.Get<SessionReminderJob>().RunAsync(CancellationToken.None);

        using (var db = factory.Db())
            Assert.False(await db.Context.Notifications.AnyAsync(x =>
                x.SubjectId == moved && x.Type == NotificationType.SessionReminder));
    }

    [Fact]
    public async Task Reading_a_conversation_never_marks_a_notification_raised_after_the_read()
    {
        var userId = await factory.UserIdAsync(MessagingApiFactory.Finley);
        var subject = Guid.NewGuid();
        var readAt = DateTime.UtcNow;

        using (var db = factory.Db())
        {
            db.Context.Notifications.Add(Notification.Create(userId, NotificationType.ChatMessage, "Before", "b",
                "/athlete/messages", subject, $"before:{subject}", false, readAt.AddSeconds(-5)));
            db.Context.Notifications.Add(Notification.Create(userId, NotificationType.ChatMessage, "After", "a",
                "/athlete/messages", subject, $"after:{subject}", false, readAt.AddSeconds(1)));
            await db.Context.SaveChangesAsync();
        }

        using (var db = factory.Db())
            await db.Get<BeyondMovement.Modules.Notifications.Features.NotificationInbox>()
                .MarkSubjectReadAsync(userId, subject, readAt);

        using (var db = factory.Db())
        {
            var rows = await db.Context.Notifications.Where(x => x.SubjectId == subject).ToListAsync();
            Assert.NotNull(rows.Single(x => x.Title == "Before").ReadAtUtc);
            Assert.Null(rows.Single(x => x.Title == "After").ReadAtUtc);
        }
    }

    [Fact]
    public void A_booking_first_seen_by_the_webhook_is_still_credited_to_the_athlete_who_made_it()
    {
        var athleteId = Guid.NewGuid();
        var fromWebhook = SchedulingChange.Record(Guid.NewGuid(), SchedulingChangeType.Booked, "invitee", DateTime.UtcNow);

        fromWebhook.AttributeTo(athleteId);
        Assert.Equal(athleteId, fromWebhook.InitiatedByUserId);

        // Once it has been announced, it is history: nothing rewrites who it was for.
        var published = SchedulingChange.Record(Guid.NewGuid(), SchedulingChangeType.Booked, "other", DateTime.UtcNow);
        published.MarkPublished(DateTime.UtcNow);
        published.AttributeTo(athleteId);
        Assert.Null(published.InitiatedByUserId);
    }

    [Fact]
    public async Task The_coach_is_reminded_of_an_observation_two_days_ahead()
    {
        var adminId = await factory.AdminIdAsync();
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Ellis);
        var profileId = await factory.ProfileIdAsync(MessagingApiFactory.Ellis);
        var now = DateTime.UtcNow;

        Guid observation, ordinary;
        using (var db = factory.Db())
        {
            var start = now.AddHours(40);
            var o = Session.CreateObservation(adminId, profileId, start, start.AddHours(2), "Stadium", false,
                now.AddDays(-5), ObservationKind.Match);
            db.Context.Sessions.Add(o);
            observation = o.Id;
            ordinary = AddSession(db, adminId, profileId, now.AddHours(40), now.AddDays(-5));
            await db.Context.SaveChangesAsync();
        }

        using (var db = factory.Db()) await db.Get<SessionReminderJob>().RunAsync(CancellationToken.None);

        using (var db = factory.Db())
        {
            var reminders = await db.Context.Notifications
                .Where(x => x.SubjectId == observation || x.SubjectId == ordinary).ToListAsync();
            var only = Assert.Single(reminders);
            Assert.Equal(observation, only.SubjectId);
            Assert.Equal(adminId, only.RecipientUserId);
            Assert.Equal("Observation in two days", only.Title);
            Assert.StartsWith("Match observation with Ellis Message", only.Body);
            Assert.DoesNotContain(reminders, x => x.RecipientUserId == athleteId);
        }
    }

    [Fact]
    public async Task What_the_coach_books_or_records_ahead_is_announced_to_the_athlete()
    {
        var admin = await factory.AdminAsync();
        var adminId = await factory.AdminIdAsync();
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Gray);
        var profileId = await factory.ProfileIdAsync(MessagingApiFactory.Gray);
        var start = DateTime.UtcNow.AddDays(5);

        var observation = await admin.PostAsJsonAsync("/api/v1/sessions/observations", new
        {
            athleteProfileId = profileId, startUtc = start, endUtc = start.AddHours(2),
            deductSession = false, kind = "Online"
        });
        Assert.Equal(HttpStatusCode.Created, observation.StatusCode);
        var session = await admin.PostAsJsonAsync("/api/v1/sessions/manual", new
        {
            athleteProfileId = profileId, startUtc = start.AddDays(1), endUtc = start.AddDays(1).AddHours(1),
            deliveryType = "FaceToFace"
        });
        Assert.Equal(HttpStatusCode.Created, session.StatusCode);

        using (var db = factory.Db()) await db.Get<SchedulingChangeNotificationJob>().RunAsync(CancellationToken.None);

        using (var db = factory.Db())
        {
            var booked = await db.Context.Notifications
                .Where(x => x.RecipientUserId == athleteId && x.Type == NotificationType.SessionBooked)
                .Select(x => x.Body).ToListAsync();
            Assert.Contains(booked, x => x.StartsWith("Your online observation is booked for"));
            Assert.Contains(booked, x => x.StartsWith("Your face-to-face session is booked for"));

            // The coach made them, so the coach is not told.
            Assert.False(await db.Context.Notifications.AnyAsync(x =>
                x.RecipientUserId == adminId && x.Type == NotificationType.SessionBooked
                && x.Body.Contains("Gray")));
        }
    }

    // =================================================================== helpers

    private async Task PublishAsync(NotificationDraft draft)
    {
        using var db = factory.Db();
        await db.Get<NotificationPublisher>().PublishAsync(draft);
    }

    /// <summary>Stores a notification without delivering it, so a test can drive delivery itself.</summary>
    private async Task<Guid> StoreAsync(Guid userId, NotificationType type, string key)
    {
        using var db = factory.Db();
        var row = Notification.Create(userId, type, "Test", "Body", "/athlete", null, key, false, DateTime.UtcNow);
        db.Context.Notifications.Add(row);
        await db.Context.SaveChangesAsync();
        return row.Id;
    }

    private static Guid AddSession(MessagingApiFactory.DbHandle db, Guid coachId, Guid profileId, DateTime startUtc,
        DateTime createdAtUtc)
    {
        var id = Guid.NewGuid().ToString("N");
        var session = Session.Create(coachId, profileId, new CalendlySessionData(
            $"https://calendly.test/events/{id}", $"https://calendly.test/invitees/{id}", "https://calendly.test/types/online",
            startUtc, startUtc.AddHours(1), DeliveryType.Online, "Zoom", null, null, null), createdAtUtc);
        db.Context.Sessions.Add(session);
        return session.Id;
    }

    private static async Task<Guid> OptionAsync(HttpClient admin, string name, int sessions, long priceMinor)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/package-options", new
        {
            name = $"{name}",
            sessions,
            defaultPriceMinor = priceMinor,
            features = Features.Open("Weekly video call")
        });
        if (response.StatusCode != HttpStatusCode.Created)
            Assert.Fail($"option {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task SubscribeAsync(HttpClient client, string endpoint) =>
        (await client.PutAsJsonAsync("/api/v1/notifications/push/subscription",
            new { endpoint, keys = new { p256dh = "BKeyKeyKey", auth = "authauth" } })).EnsureSuccessStatusCode();

    private static Task<JsonElement> Badges(HttpClient client) => client.GetFromJsonAsync<JsonElement>("/api/v1/me/badges");

    private static List<string> Titles(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("title").GetString()!)];

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString();
}
