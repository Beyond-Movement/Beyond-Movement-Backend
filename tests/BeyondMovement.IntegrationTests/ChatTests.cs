using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Modules.Chat.Domain;
using BeyondMovement.Modules.Notifications.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// Coach ↔ athlete chat: one conversation per athlete, idempotent sends, polling by sequence,
/// unread counts, voice notes and photos through verified uploads, and who may see what.
/// Storage and push are fakes; the endpoints, database, constraints and migrations are real.
/// </summary>
public sealed class ChatTests(MessagingApiFactory factory) : IClassFixture<MessagingApiFactory>
{
    private static readonly byte[] M4aHeader = [0x00, 0x00, 0x00, 0x20, .. "ftypM4A "u8, 0x00, 0x00, 0x02, 0x00];
    private static readonly byte[] JpegHeader = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. "JFIF"u8, 0x00, 0x01];

    private static byte[] File(byte[] header, int size = 400)
    {
        var bytes = new byte[size];
        header.CopyTo(bytes, 0);
        return bytes;
    }

    // ================================================================ conversations

    [Fact]
    public async Task Coach_and_athlete_open_the_same_single_conversation()
    {
        var admin = await factory.AdminAsync();
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Casey);

        var fromAdmin = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/chat/conversations/athletes/{athleteId}");
        var fromAthlete = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/chat/conversation");
        var again = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/chat/conversations/athletes/{athleteId}");

        Assert.Equal(fromAdmin.GetProperty("id").GetGuid(), fromAthlete.GetProperty("id").GetGuid());
        Assert.Equal(fromAdmin.GetProperty("id").GetGuid(), again.GetProperty("id").GetGuid());
        Assert.Equal("Casey Message", fromAdmin.GetProperty("counterpartName").GetString());
        Assert.Equal("Integration Admin", fromAthlete.GetProperty("counterpartName").GetString());

        using var db = factory.Db();
        Assert.Equal(1, await db.Context.Conversations.CountAsync(x => x.AthleteUserId == athleteId));
    }

    [Fact]
    public async Task Nobody_reaches_a_conversation_that_is_not_theirs()
    {
        var admin = await factory.AdminAsync();
        var drew = await factory.AthleteAsync(MessagingApiFactory.Drew);
        var ellis = await factory.AthleteAsync(MessagingApiFactory.Ellis);
        var foreignId = await factory.UserIdAsync(MessagingApiFactory.Foreign);

        // Another coach's athlete looks exactly like one that does not exist.
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync($"/api/v1/chat/conversations/athletes/{foreignId}")).StatusCode);

        // One athlete cannot read, write to or mark another athlete's conversation.
        var drewsConversation = await ConversationIdAsync(drew);
        Assert.Equal(HttpStatusCode.NotFound, (await ellis.GetAsync($"/api/v1/chat/conversations/{drewsConversation}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendTextAsync(ellis, drewsConversation, "hi")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await ellis.PostAsJsonAsync($"/api/v1/chat/conversations/{drewsConversation}/read", new { upToSequence = 99 })).StatusCode);

        // The Admin-only list is Admin-only.
        Assert.Equal(HttpStatusCode.Forbidden, (await ellis.GetAsync("/api/v1/chat/conversations")).StatusCode);
    }

    // ================================================================== messages

    [Fact]
    public async Task A_text_message_reaches_the_other_side_and_counts_as_unread_until_read()
    {
        var admin = await factory.AdminAsync();
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Ellis);
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Ellis);
        var conversation = await ConversationIdAsync(athlete);

        var sent = await SendTextAsync(athlete, conversation, "  Felt great after today's session  ");
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);
        var message = await sent.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Felt great after today's session", message.GetProperty("text").GetString());
        Assert.Equal("Athlete", message.GetProperty("senderRole").GetString());

        var badges = await admin.GetFromJsonAsync<JsonElement>("/api/v1/me/badges");
        Assert.True(badges.GetProperty("unreadMessages").GetInt32() >= 1);

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/v1/chat/conversations");
        var row = list.EnumerateArray().Single(x => x.GetProperty("athleteUserId").GetGuid() == athleteId);
        Assert.Equal(1, row.GetProperty("unreadCount").GetInt32());
        Assert.Equal("Felt great after today's session", row.GetProperty("lastMessagePreview").GetString());
        Assert.Equal("Athlete", row.GetProperty("lastMessageFrom").GetString());

        // The coach opens the thread and reads up to the last message on screen.
        var read = await admin.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/read",
            new { upToSequence = message.GetProperty("sequence").GetInt64() });
        Assert.Equal(0, (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("unreadCount").GetInt32());

        // The athlete's own view now shows it seen.
        var page = await athlete.GetFromJsonAsync<JsonElement>($"/api/v1/chat/conversations/{conversation}/messages");
        Assert.Equal(message.GetProperty("sequence").GetInt64(), page.GetProperty("counterpartReadUpTo").GetInt64());
    }

    [Fact]
    public async Task A_retried_send_is_stored_once_and_a_reused_id_for_other_text_is_refused()
    {
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Finley);
        var conversation = await ConversationIdAsync(athlete);
        var clientId = Guid.NewGuid();

        var first = await SendTextAsync(athlete, conversation, "Running late", clientId);
        var retry = await SendTextAsync(athlete, conversation, "Running late", clientId);
        var different = await SendTextAsync(athlete, conversation, "Something else", clientId);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal((await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid(),
            (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        Assert.Equal("CHAT_CLIENT_MESSAGE_ID_REUSED", await ErrorCodeAsync(different));

        using var db = factory.Db();
        Assert.Equal(1, await db.Context.ChatMessages.CountAsync(x => x.ClientMessageId == clientId));
    }

    [Fact]
    public async Task Concurrent_sends_are_numbered_in_order_and_polling_misses_none()
    {
        var admin = await factory.AdminAsync();
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Gray);
        var conversation = await ConversationIdAsync(athlete);

        var latest = await athlete.GetFromJsonAsync<JsonElement>($"/api/v1/chat/conversations/{conversation}/messages");
        var cursor = latest.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("sequence").GetInt64())
            .DefaultIfEmpty(0).Max();

        // Both sides at once, many times: the per-conversation lock serialises them.
        var sends = Enumerable.Range(0, 12).Select(i =>
            SendTextAsync(i % 2 == 0 ? admin : athlete, conversation, $"message {i}"));
        foreach (var response in await Task.WhenAll(sends))
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        // Polling in small pages from the old cursor sees every message exactly once, in order.
        var seen = new List<long>();
        while (true)
        {
            var page = await athlete.GetFromJsonAsync<JsonElement>(
                $"/api/v1/chat/conversations/{conversation}/messages?after={cursor}&limit=5");
            var items = page.GetProperty("items").EnumerateArray().ToList();
            seen.AddRange(items.Select(x => x.GetProperty("sequence").GetInt64()));
            if (items.Count > 0) cursor = seen[^1];
            if (!page.GetProperty("hasMore").GetBoolean()) break;
        }

        Assert.Equal(12, seen.Count);
        Assert.Equal(seen.OrderBy(x => x), seen);
        Assert.Equal(seen.Count, seen.Distinct().Count());

        // And scrolling back from the newest reaches the same messages.
        var back = await athlete.GetFromJsonAsync<JsonElement>(
            $"/api/v1/chat/conversations/{conversation}/messages?before={seen[^1] + 1}&limit=12");
        Assert.Equal(seen, back.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("sequence").GetInt64()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_text_message_is_refused(string text)
    {
        const string kind = "Text";
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var conversation = await ConversationIdAsync(athlete);

        var response = await athlete.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/messages",
            new { clientMessageId = Guid.NewGuid(), kind, text });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("CHAT_MESSAGE_EMPTY", await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task A_message_over_4000_characters_is_refused()
    {
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var conversation = await ConversationIdAsync(athlete);

        var response = await SendTextAsync(athlete, conversation, new string('x', 4001));

        Assert.Equal("CHAT_MESSAGE_TOO_LONG", await ErrorCodeAsync(response));
    }

    // ============================================================ notifications

    [Fact]
    public async Task A_burst_of_messages_raises_one_notification_which_reading_clears()
    {
        var admin = await factory.AdminAsync();
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Drew);
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Drew);
        var conversation = await ConversationIdAsync(athlete);

        // Start from a read conversation so this burst is the first unread.
        await ReadAllAsync(athlete, conversation);

        var endpoint = FakeWebPushSender.NewEndpoint();
        await SubscribeAsync(athlete, endpoint);

        foreach (var text in new[] { "Good work today", "Remember the breathing drill", "See you Thursday" })
            Assert.Equal(HttpStatusCode.Created, (await SendTextAsync(admin, conversation, text)).StatusCode);

        using (var db = factory.Db())
        {
            var notifications = await db.Context.Notifications
                .Where(x => x.RecipientUserId == athleteId && x.Type == NotificationType.ChatMessage && x.SubjectId == conversation)
                .ToListAsync();

            var burst = Assert.Single(notifications, x => x.ReadAtUtc == null);
            Assert.Equal("New message from Integration Admin", burst.Title);
            Assert.Equal("Good work today", burst.Body);
            Assert.Equal("/athlete/messages", burst.Link);
            Assert.Equal(DeliveryStatus.Skipped, burst.EmailStatus);   // chat never emails
        }

        var pushed = Assert.Single(factory.Push.SentTo(endpoint));
        Assert.Equal("/athlete/messages", pushed.Link);

        await ReadAllAsync(athlete, conversation);

        var badges = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/badges");
        Assert.Equal(0, badges.GetProperty("unreadMessages").GetInt32());

        using (var db = factory.Db())
            Assert.False(await db.Context.Notifications.AnyAsync(x =>
                x.RecipientUserId == athleteId && x.SubjectId == conversation && x.ReadAtUtc == null));
    }

    [Fact]
    public async Task A_message_read_before_its_push_was_due_is_not_pushed()
    {
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Casey);
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var endpoint = FakeWebPushSender.NewEndpoint();
        await SubscribeAsync(athlete, endpoint);

        Guid id;
        using (var db = factory.Db())
        {
            var notification = Notification.Create(athleteId, NotificationType.ChatMessage, "New message", "Hi",
                "/athlete/messages", Guid.NewGuid(), $"chat-test:{Guid.NewGuid()}", false, DateTime.UtcNow);
            notification.MarkRead(DateTime.UtcNow);
            db.Context.Notifications.Add(notification);
            await db.Context.SaveChangesAsync();
            id = notification.Id;
        }

        using (var db = factory.Db())
            await db.Get<NotificationDeliveryJob>().DeliverAsync(id, CancellationToken.None);

        using (var db = factory.Db())
        {
            var row = await db.Context.Notifications.SingleAsync(x => x.Id == id);
            Assert.Equal(DeliveryStatus.Skipped, row.PushStatus);
        }
        Assert.Empty(factory.Push.SentTo(endpoint));
    }

    // =================================================================== uploads

    [Fact]
    public async Task A_voice_note_is_uploaded_verified_and_played_back_with_its_waveform()
    {
        var admin = await factory.AdminAsync();
        var athleteId = await factory.UserIdAsync(MessagingApiFactory.Ellis);
        var conversation = await AdminConversationIdAsync(admin, athleteId);
        var bytes = File(M4aHeader, 2048);

        // Safari's recorder reports a codec parameter; storage is told the bare type.
        var upload = await RequestUploadAsync(admin, conversation, "Voice", "audio/mp4;codecs=mp4a.40.2", bytes.Length);
        Assert.Equal("audio/mp4", upload.GetProperty("requiredHeaders").GetProperty("Content-Type").GetString());
        var attachmentId = upload.GetProperty("attachmentId").GetGuid();

        // Sending before the PUT lands: not an error the user caused, so nothing is discarded.
        var early = await SendVoiceAsync(admin, conversation, attachmentId, 4200, [10, 200, 90]);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("CHAT_ATTACHMENT_UPLOAD_PENDING", await ErrorCodeAsync(early));

        var key = factory.Storage.SimulatePut(upload.GetProperty("uploadUrl").GetString()!, bytes, "audio/mp4");
        Assert.Matches($"^chat/{conversation}/voice/\\d{{4}}/\\d{{2}}/{attachmentId}\\.m4a$", key);

        var sent = await SendVoiceAsync(admin, conversation, attachmentId, 4200, [10, 200, 90]);
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);

        var message = await sent.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Voice", message.GetProperty("kind").GetString());
        var attachment = message.GetProperty("attachment");
        Assert.Equal(4200, attachment.GetProperty("durationMs").GetInt32());
        Assert.Equal([10, 200, 90], attachment.GetProperty("waveform").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Contains("verb=GET", attachment.GetProperty("url").GetString());

        // The same upload cannot be sent twice as two messages.
        var reuse = await SendVoiceAsync(admin, conversation, attachmentId, 4200, null);
        Assert.Equal("CHAT_ATTACHMENT_NOT_FOUND", await ErrorCodeAsync(reuse));

        // The preview never leaks content.
        var list = await admin.GetFromJsonAsync<JsonElement>("/api/v1/chat/conversations");
        Assert.Equal("Voice note", list.EnumerateArray()
            .Single(x => x.GetProperty("id").GetGuid() == conversation).GetProperty("lastMessagePreview").GetString());
    }

    [Fact]
    public async Task A_file_that_is_not_what_it_claims_is_discarded()
    {
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Finley);
        var conversation = await ConversationIdAsync(athlete);
        var notJpeg = File([.. "<html>not an image"u8], 300);

        var upload = await RequestUploadAsync(athlete, conversation, "Image", "image/jpeg", notJpeg.Length);
        var attachmentId = upload.GetProperty("attachmentId").GetGuid();
        var key = factory.Storage.SimulatePut(upload.GetProperty("uploadUrl").GetString()!, notJpeg, "image/jpeg");

        var sent = await athlete.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/messages",
            new { clientMessageId = Guid.NewGuid(), kind = "Image", attachmentId });

        Assert.Equal((HttpStatusCode)422, sent.StatusCode);
        Assert.Equal("CHAT_ATTACHMENT_UPLOAD_INVALID", await ErrorCodeAsync(sent));
        Assert.False(factory.Storage.Exists(key));

        using var db = factory.Db();
        Assert.False(await db.Context.ChatAttachments.AnyAsync(x => x.Id == attachmentId && x.Status != ChatAttachmentStatus.Deleting));
    }

    [Fact]
    public async Task A_photo_is_sent_and_its_kind_must_match_the_upload()
    {
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Finley);
        var conversation = await ConversationIdAsync(athlete);
        var jpeg = File(JpegHeader, 900);

        var upload = await RequestUploadAsync(athlete, conversation, "Image", "image/jpeg", jpeg.Length);
        var attachmentId = upload.GetProperty("attachmentId").GetGuid();
        factory.Storage.SimulatePut(upload.GetProperty("uploadUrl").GetString()!, jpeg, "image/jpeg");

        var asVoice = await SendVoiceAsync(athlete, conversation, attachmentId, 1000, null);
        Assert.Equal("CHAT_ATTACHMENT_KIND_MISMATCH", await ErrorCodeAsync(asVoice));

        var sent = await athlete.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/messages",
            new { clientMessageId = Guid.NewGuid(), kind = "Image", attachmentId });
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);
        Assert.Equal("Image", (await sent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("kind").GetString());
    }

    [Theory]
    [InlineData("Image", "image/gif", 100, "CHAT_ATTACHMENT_TYPE_UNSUPPORTED")]
    [InlineData("Voice", "image/jpeg", 100, "CHAT_ATTACHMENT_TYPE_UNSUPPORTED")]
    [InlineData("Voice", "audio/webm", 0, "CHAT_ATTACHMENT_TOO_LARGE")]
    [InlineData("Image", "image/png", 10 * 1024 * 1024 + 1, "CHAT_ATTACHMENT_TOO_LARGE")]
    public async Task Uploads_outside_the_allowed_types_and_sizes_are_refused(
        string kind, string contentType, long size, string code)
    {
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var conversation = await ConversationIdAsync(athlete);

        var response = await athlete.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/attachments",
            new { kind, contentType, sizeBytes = size });

        Assert.Equal(code, await ErrorCodeAsync(response));
    }

    [Fact]
    public async Task A_voice_note_needs_a_duration_within_five_minutes()
    {
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var conversation = await ConversationIdAsync(athlete);

        var tooLong = await SendVoiceAsync(athlete, conversation, Guid.NewGuid(), 5 * 60 * 1000 + 1, null);
        var badWave = await SendVoiceAsync(athlete, conversation, Guid.NewGuid(), 1000, [300]);

        Assert.Equal("CHAT_VOICE_DURATION_INVALID", await ErrorCodeAsync(tooLong));
        Assert.Equal("CHAT_WAVEFORM_INVALID", await ErrorCodeAsync(badWave));
    }

    // =================================================================== helpers

    private static async Task<Guid> ConversationIdAsync(HttpClient athlete) =>
        (await athlete.GetFromJsonAsync<JsonElement>("/api/v1/chat/conversation")).GetProperty("id").GetGuid();

    private static async Task<Guid> AdminConversationIdAsync(HttpClient admin, Guid athleteUserId) =>
        (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/chat/conversations/athletes/{athleteUserId}"))
            .GetProperty("id").GetGuid();

    private static Task<HttpResponseMessage> SendTextAsync(HttpClient client, Guid conversation, string text, Guid? clientId = null) =>
        client.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/messages",
            new { clientMessageId = clientId ?? Guid.NewGuid(), kind = "Text", text });

    private static Task<HttpResponseMessage> SendVoiceAsync(HttpClient client, Guid conversation, Guid attachmentId,
        int durationMs, int[]? waveform) =>
        client.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/messages",
            new { clientMessageId = Guid.NewGuid(), kind = "Voice", attachmentId, durationMs, waveform });

    private static async Task<JsonElement> RequestUploadAsync(HttpClient client, Guid conversation, string kind,
        string contentType, long size)
    {
        var response = await client.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/attachments",
            new { kind, contentType, sizeBytes = size });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task ReadAllAsync(HttpClient client, Guid conversation) =>
        (await client.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation}/read",
            new { upToSequence = long.MaxValue })).EnsureSuccessStatusCode();

    private static async Task SubscribeAsync(HttpClient client, string endpoint) =>
        (await client.PutAsJsonAsync("/api/v1/notifications/push/subscription",
            new { endpoint, keys = new { p256dh = "BKeyKeyKey", auth = "authauth" } })).EnsureSuccessStatusCode();

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString();
}
