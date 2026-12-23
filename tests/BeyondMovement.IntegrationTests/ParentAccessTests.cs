using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Api.Parents;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Services;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own database: parents, links and follow-up calls are counted here.</summary>
public sealed class ParentApiFactory : PurchaseApiFactory;

/// <summary>
/// Parent accounts: the coach adds a parent to an athlete; the parent books, pays and asks for
/// follow-up calls as their child, and is refused the child's tasks and chat.
/// </summary>
public sealed class ParentAccessTests(ParentApiFactory factory) : IClassFixture<ParentApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string ParentPassword = "Parent#Strong2026";
    private static int _counter;

    private async Task<HttpClient> SignInAsync(string email, string password)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        await Ok(response);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("accessToken").GetString());
        return client;
    }

    private Task<HttpClient> AdminAsync() => SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);

    private static async Task Ok(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            Assert.Fail($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<string> CodeOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString()!;

    private async Task<string> FindCodeAsync(string email)
    {
        using var scope = factory.Services.CreateScope();
        var outbox = scope.ServiceProvider.GetRequiredService<TestEmailOutbox>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenService>();
        var invitation = await db.Invitations.AsNoTracking()
            .Where(i => i.Email == email).OrderByDescending(i => i.UpdatedAtUtc).FirstAsync();
        var code = outbox.Messages
            .SelectMany(m => m.TextBody.Split(['\n', ' '], StringSplitOptions.RemoveEmptyEntries))
            .Select(word => word.Trim())
            .FirstOrDefault(word => tokens.Hash(InvitationCode.Normalize(word)) == invitation.CodeHash);
        Assert.NotNull(code);
        return code!;
    }

    private async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<Guid> ProfileIdAsync(Guid athleteUserId) =>
        QueryAsync(db => db.AthleteProfiles.Where(x => x.UserId == athleteUserId).Select(x => x.Id).SingleAsync());

    /// <summary>The coach adds a new parent to an athlete; the parent registers and names themself.</summary>
    private async Task<(HttpClient Parent, string Email)> NewParentAsync(HttpClient admin, Guid athleteUserId)
    {
        var email = $"parent{Interlocked.Increment(ref _counter)}@nowhere.test";
        var add = await admin.PostAsJsonAsync($"/api/v1/athletes/{athleteUserId}/parents", new { email });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        Assert.Equal("Invited", (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var anonymous = factory.CreateClient();
        var validated = await anonymous.GetFromJsonAsync<JsonElement>(
            $"/api/v1/invitations/validate?code={Uri.EscapeDataString(await FindCodeAsync(email))}");
        Assert.Equal("Parent", validated.GetProperty("role").GetString());

        var register = await anonymous.PostAsJsonAsync("/api/v1/auth/register", new
        {
            registrationToken = validated.GetProperty("registrationToken").GetString(),
            password = ParentPassword
        });
        await Ok(register);
        var body = await register.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Parent", body.GetProperty("user").GetProperty("role").GetString());

        var parent = await SignInAsync(email, ParentPassword);
        await Ok(await parent.PutAsJsonAsync("/api/v1/parent/me", new { fullName = "Mona Parent", phone = "010 1234 5678" }));
        return (parent, email);
    }

    private static HttpRequestMessage AsChild(HttpMethod method, string path, Guid athleteProfileId, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(ParentAccessMiddleware.AthleteHeader, athleteProfileId.ToString());
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    // ------------------------------------------------------------------ the gate

    [Fact]
    public async Task A_parent_acts_for_their_child_and_never_sees_tasks_or_chat()
    {
        var admin = await AdminAsync();
        var (childUserId, childEmail) = await factory.NewAthleteAsync();
        var (strangerUserId, _) = await factory.NewAthleteAsync();
        var child = await ProfileIdAsync(childUserId);
        var stranger = await ProfileIdAsync(strangerUserId);
        var (parent, _) = await NewParentAsync(admin, childUserId);

        var me = await parent.GetFromJsonAsync<JsonElement>("/api/v1/auth/me");
        Assert.True(me.GetProperty("profileCompleted").GetBoolean());

        var children = await parent.GetFromJsonAsync<JsonElement>("/api/v1/parent/children");
        var only = Assert.Single(children.EnumerateArray());
        Assert.Equal(child, only.GetProperty("athleteId").GetGuid());

        // As the child: sessions, packages, purchases, observations, announcements.
        foreach (var path in new[]
                 {
                     "/api/v1/sessions/upcoming?limit=10", "/api/v1/me/packages", "/api/v1/catalogue",
                     "/api/v1/me/observation-requests", "/api/v1/me/announcements", "/api/v1/me/follow-up-requests"
                 })
        {
            var response = await parent.SendAsync(AsChild(HttpMethod.Get, path, child));
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent,
                $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        // Reached as the child: the child has bought nothing yet, so there is no current purchase.
        var purchase = await parent.SendAsync(AsChild(HttpMethod.Get, "/api/v1/me/purchases/current", child));
        Assert.Equal("PURCHASE_NOT_FOUND", await CodeOf(purchase));

        // Without saying which child, or for someone else's: refused.
        var noChild = await parent.GetAsync("/api/v1/sessions/upcoming?limit=10");
        Assert.Equal(HttpStatusCode.BadRequest, noChild.StatusCode);
        Assert.Equal("ATHLETE_REQUIRED", await CodeOf(noChild));
        var notMine = await parent.SendAsync(AsChild(HttpMethod.Get, "/api/v1/sessions/upcoming?limit=10", stranger));
        Assert.Equal(HttpStatusCode.NotFound, notMine.StatusCode);

        // Tasks, chat, the child's profile and the coach's endpoints: refused, with or without the header.
        foreach (var path in new[]
                 {
                     "/api/v1/me/notes", "/api/v1/chat/conversation", "/api/v1/chat/conversations",
                     "/api/v1/athletes/me/profile", "/api/v1/me/quote", "/api/v1/athletes", "/api/v1/follow-up-requests",
                     "/api/v1/me/letter"
                 })
        {
            foreach (var withHeader in new[] { false, true })
            {
                var response = withHeader
                    ? await parent.SendAsync(AsChild(HttpMethod.Get, path, child))
                    : await parent.GetAsync(path);
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden,
                    $"{path} (header {withHeader}): {(int)response.StatusCode}");
            }
        }
        var send = await parent.SendAsync(AsChild(HttpMethod.Post, "/api/v1/chat/conversations/00000000-0000-0000-0000-000000000001/messages", child,
            new { text = "hi", clientMessageId = Guid.NewGuid() }));
        Assert.Equal(HttpStatusCode.Forbidden, send.StatusCode);

        // Their own things: notifications and badges, with no chat in them.
        await Ok(await parent.GetAsync("/api/v1/notifications"));
        var badges = await parent.GetFromJsonAsync<JsonElement>("/api/v1/me/badges");
        Assert.Equal(0, badges.GetProperty("unreadMessages").GetInt32());

        // The athlete's own login is unaffected and still cannot ask for a follow-up call.
        var athlete = await SignInAsync(childEmail, AthleteApiFactory.AthletePassword);
        await Ok(await athlete.GetAsync("/api/v1/me/notes"));
        var athleteAsks = await athlete.PostAsJsonAsync("/api/v1/me/follow-up-requests",
            new { requestedStartUtc = DateTime.UtcNow.AddDays(3) });
        Assert.Equal(HttpStatusCode.Forbidden, athleteAsks.StatusCode);
        Assert.Equal("PARENT_ONLY", await CodeOf(athleteAsks));
    }

    [Fact]
    public async Task A_parent_can_have_several_children_and_lose_access_when_unlinked()
    {
        var admin = await AdminAsync();
        var (firstUserId, firstEmail) = await factory.NewAthleteAsync();
        var (secondUserId, _) = await factory.NewAthleteAsync();
        var second = await ProfileIdAsync(secondUserId);
        var (parent, parentEmail) = await NewParentAsync(admin, firstUserId);

        // An existing parent is linked at once, no new code; they hear about it.
        var link = await admin.PostAsJsonAsync($"/api/v1/athletes/{secondUserId}/parents", new { email = parentEmail });
        Assert.Equal(HttpStatusCode.Created, link.StatusCode);
        Assert.Equal("Linked", (await link.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Equal(2, (await parent.GetFromJsonAsync<JsonElement>("/api/v1/parent/children")).GetArrayLength());
        var parentId = await QueryAsync(db => db.Users.Where(x => x.Email == parentEmail).Select(x => x.Id).SingleAsync());
        Assert.True(await QueryAsync(db => db.Notifications.AnyAsync(x => x.RecipientUserId == parentId
            && x.Type == NotificationType.ParentLinked)));

        // The coach sees both parents' state on the athlete; an athlete's email cannot be a parent's.
        var parents = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/athletes/{secondUserId}/parents");
        Assert.Equal("Linked", Assert.Single(parents.EnumerateArray()).GetProperty("status").GetString());
        var athleteAsParent = await admin.PostAsJsonAsync($"/api/v1/athletes/{secondUserId}/parents", new { email = firstEmail });
        Assert.Equal(HttpStatusCode.Conflict, athleteAsParent.StatusCode);
        Assert.Equal("EMAIL_NOT_A_PARENT", await CodeOf(athleteAsParent));

        // Unlinked: that child is gone from their list and their requests for it are refused.
        Assert.Equal(HttpStatusCode.NoContent,
            (await admin.DeleteAsync($"/api/v1/athletes/{secondUserId}/parents/{parentId}")).StatusCode);
        Assert.Equal(1, (await parent.GetFromJsonAsync<JsonElement>("/api/v1/parent/children")).GetArrayLength());
        var gone = await parent.SendAsync(AsChild(HttpMethod.Get, "/api/v1/me/packages", second));
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Parents_get_their_childs_notifications_but_never_chat()
    {
        var admin = await AdminAsync();
        var (childUserId, _) = await factory.NewAthleteAsync();
        var child = await ProfileIdAsync(childUserId);
        var (_, parentEmail) = await NewParentAsync(admin, childUserId);
        var parentId = await QueryAsync(db => db.Users.Where(x => x.Email == parentEmail).Select(x => x.Id).SingleAsync());

        using (var scope = factory.Services.CreateScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<NotificationPublisher>();
            await publisher.PublishAsync([
                new NotificationDraft(childUserId, NotificationType.PaymentConfirmed, "Payment confirmed",
                    "Your package is active.", "/athlete/sessions/abc", null, $"test:payment:{child}"),
                new NotificationDraft(childUserId, NotificationType.ChatMessage, "New message",
                    "Private.", "/athlete/messages", null, $"test:chat:{child}"),
                new NotificationDraft(childUserId, NotificationType.SessionBooked, "Session booked",
                    "Booked by the athlete.", "/athlete", null, $"test:own:{child}") { ParentsOnly = true }
            ]);
        }

        var mine = await QueryAsync(db => db.Notifications.Where(x => x.RecipientUserId == parentId
            && x.Type != NotificationType.ParentLinked).ToListAsync());
        Assert.Equal(2, mine.Count);
        var payment = Assert.Single(mine, x => x.Type == NotificationType.PaymentConfirmed);
        Assert.StartsWith("Purchaser", payment.Body);
        Assert.Equal($"/parent/sessions/abc?athlete={child}", payment.Link);
        Assert.DoesNotContain(mine, x => x.Type == NotificationType.ChatMessage);

        // The athlete got their own two, not the one they caused themself.
        var athletes = await QueryAsync(db => db.Notifications.Where(x => x.RecipientUserId == childUserId
            && x.DedupKey.StartsWith("test:")).ToListAsync());
        Assert.Equal(2, athletes.Count);
    }

    // ---------------------------------------------------------- follow-up calls

    [Fact]
    public async Task A_parent_asks_for_a_monthly_follow_up_call_and_the_coach_answers()
    {
        var admin = await AdminAsync();
        var (childUserId, childEmail) = await factory.NewAthleteAsync();
        var child = await ProfileIdAsync(childUserId);
        var (parent, _) = await NewParentAsync(admin, childUserId);

        // Never the same day. "Now" is today in the coach's zone at any hour; "in 30 minutes" is
        // tomorrow there in the last half hour before her midnight.
        var sameDay = await parent.SendAsync(AsChild(HttpMethod.Post, "/api/v1/me/follow-up-requests", child,
            new { requestedStartUtc = DateTime.UtcNow }));
        Assert.Equal(HttpStatusCode.BadRequest, sameDay.StatusCode);
        Assert.Equal("FOLLOW_UP_TOO_SOON", await CodeOf(sameDay));

        // A day well inside next month, so the month check is deterministic.
        var nextMonth = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 10, 12, 0, 0, DateTimeKind.Utc).AddMonths(1);
        var asked = await parent.SendAsync(AsChild(HttpMethod.Post, "/api/v1/me/follow-up-requests", child,
            new { requestedStartUtc = nextMonth, note = "How is she doing?" }));
        Assert.Equal(HttpStatusCode.Created, asked.StatusCode);
        var request = await asked.Content.ReadFromJsonAsync<JsonElement>();
        var id = request.GetProperty("id").GetGuid();
        Assert.Equal(30, request.GetProperty("durationMinutes").GetInt32());
        Assert.Equal("Mona Parent", request.GetProperty("parentName").GetString());

        // One a month.
        var again = await parent.SendAsync(AsChild(HttpMethod.Post, "/api/v1/me/follow-up-requests", child,
            new { requestedStartUtc = nextMonth.AddDays(5) }));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("FOLLOW_UP_MONTH_TAKEN", await CodeOf(again));

        // The coach's Pending tab, and her notification.
        var pending = await admin.GetFromJsonAsync<JsonElement>("/api/v1/follow-up-requests?status=Pending");
        Assert.Contains(pending.EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);
        Assert.True(await QueryAsync(db => db.Notifications.AnyAsync(x => x.SubjectId == id
            && x.Type == NotificationType.FollowUpRequested)));

        // Accepted at a time she picks: a free follow-up call on the schedule.
        var at = nextMonth.AddHours(2);
        var accept = await admin.PostAsJsonAsync($"/api/v1/follow-up-requests/{id}/accept", new { startUtc = at });
        await Ok(accept);
        var accepted = await accept.Content.ReadFromJsonAsync<JsonElement>();
        var sessionId = accepted.GetProperty("session").GetProperty("id").GetGuid();
        Assert.Equal("Accepted", accepted.GetProperty("request").GetProperty("status").GetString());
        var session = await QueryAsync(db => db.Sessions.AsNoTracking().SingleAsync(x => x.Id == sessionId));
        Assert.Equal(DeliveryType.FollowUpCall, session.DeliveryType);
        Assert.Equal(30, session.DurationMinutes);
        Assert.Null(session.PackageId);
        Assert.Equal(0, session.ConsumptionFor(SessionStatus.Attended, noShowDeducts: true));
        var acceptedTab = await admin.GetFromJsonAsync<JsonElement>("/api/v1/follow-up-requests?status=Accepted");
        Assert.Contains(acceptedTab.EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/follow-up-requests/{id}/decline", null)).StatusCode);

        // The parent sees the call; the athlete does not.
        var parentSessions = await parent.SendAsync(AsChild(HttpMethod.Get, "/api/v1/sessions/upcoming?limit=50", child));
        var listed = (await parentSessions.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items");
        Assert.Contains(listed.EnumerateArray(), x => x.GetProperty("id").GetGuid() == sessionId);
        var athlete = await SignInAsync(childEmail, AthleteApiFactory.AthletePassword);
        var athleteSessions = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/sessions/upcoming?limit=50");
        Assert.DoesNotContain(athleteSessions.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetGuid() == sessionId);
        Assert.Equal(HttpStatusCode.NotFound, (await athlete.GetAsync($"/api/v1/sessions/{sessionId}")).StatusCode);

        // The month after: asked, then withdrawn by the parent; and one declined by the coach.
        var later = await parent.SendAsync(AsChild(HttpMethod.Post, "/api/v1/me/follow-up-requests", child,
            new { requestedStartUtc = nextMonth.AddMonths(1) }));
        var laterId = (await later.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await Ok(await parent.SendAsync(AsChild(HttpMethod.Post, $"/api/v1/me/follow-up-requests/{laterId}/cancel", child)));
        var cancelledTab = await admin.GetFromJsonAsync<JsonElement>("/api/v1/follow-up-requests?status=Cancelled");
        Assert.Contains(cancelledTab.EnumerateArray(), x => x.GetProperty("id").GetGuid() == laterId);

        var retry = await parent.SendAsync(AsChild(HttpMethod.Post, "/api/v1/me/follow-up-requests", child,
            new { requestedStartUtc = nextMonth.AddMonths(1).AddDays(1) }));
        var retryId = (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await Ok(await admin.PostAsync($"/api/v1/follow-up-requests/{retryId}/decline", null));
        var parentId = accepted.GetProperty("request").GetProperty("parentUserId").GetGuid();
        Assert.True(await QueryAsync(db => db.Notifications.AnyAsync(x => x.RecipientUserId == parentId
            && x.Type == NotificationType.FollowUpDeclined)));
        Assert.True(await QueryAsync(db => db.Notifications.AnyAsync(x => x.RecipientUserId == parentId
            && x.Type == NotificationType.FollowUpAccepted)));
    }

    [Fact]
    public async Task The_coach_sees_which_parent_booked_a_session()
    {
        var admin = await AdminAsync();
        var (childUserId, _) = await factory.NewAthleteAsync();
        var child = await ProfileIdAsync(childUserId);
        var (parent, parentEmail) = await NewParentAsync(admin, childUserId);
        var parentId = await QueryAsync(db => db.Users.Where(x => x.Email == parentEmail).Select(x => x.Id).SingleAsync());
        var coachId = await QueryAsync(db => db.AthleteProfiles.Where(x => x.Id == child).Select(x => x.CoachId).SingleAsync());

        var start = DateTime.UtcNow.AddDays(4);
        var byParent = Session.CreateManual(coachId, child, start, start.AddHours(1), DeliveryType.Online, null, DateTime.UtcNow);
        var byAthlete = Session.CreateManual(coachId, child, start.AddDays(1), start.AddDays(1).AddHours(1), DeliveryType.Online, null, DateTime.UtcNow);
        await QueryAsync(async db =>
        {
            db.Sessions.AddRange(byParent, byAthlete);
            db.SchedulingChanges.Add(SchedulingChange.Record(byParent.Id, SchedulingChangeType.Booked, "app", DateTime.UtcNow,
                parentId, SchedulingActor.Parent, viaApp: true));
            db.SchedulingChanges.Add(SchedulingChange.Record(byAthlete.Id, SchedulingChangeType.Booked, "app", DateTime.UtcNow,
                childUserId, SchedulingActor.Athlete, viaApp: true));
            return await db.SaveChangesAsync();
        });

        var detail = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/sessions/{byParent.Id}");
        Assert.Equal("Mona Parent", detail.GetProperty("bookedByParentName").GetString());

        var list = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/sessions?athleteProfileId={child}&limit=10");
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal("Mona Parent", items.Single(x => x.GetProperty("id").GetGuid() == byParent.Id).GetProperty("bookedByParentName").GetString());
        Assert.Equal(JsonValueKind.Null, items.Single(x => x.GetProperty("id").GetGuid() == byAthlete.Id).GetProperty("bookedByParentName").ValueKind);
    }

    [Fact]
    public async Task A_parent_sees_their_childs_points_but_never_replies_for_them()
    {
        var admin = await AdminAsync();
        var (childUserId, _) = await factory.NewAthleteAsync();
        var profileId = await ProfileIdAsync(childUserId);
        var (parent, _) = await NewParentAsync(admin, childUserId);

        await Ok(await admin.PostAsJsonAsync("/api/v1/points/awards",
            new { athleteUserIds = new[] { childUserId }, points = 75, reason = "Brave match" }));

        // The parent hears about it too, worded with the child's name and linking to their points page.
        var parentId = await QueryAsync(db => db.ParentLinks.Where(x => x.AthleteProfileId == profileId).Select(x => x.ParentUserId).SingleAsync());
        var told = await QueryAsync(db => db.Notifications.Where(x => x.RecipientUserId == parentId
            && x.Type == BeyondMovement.Modules.Notifications.Domain.NotificationType.PointsEarned).SingleAsync());
        Assert.EndsWith("Brave match", told.Body);
        Assert.StartsWith("/parent/", told.Link);

        var balance = await parent.SendAsync(AsChild(HttpMethod.Get, "/api/v1/me/points", profileId));
        await Ok(balance);
        Assert.Equal(75, (await balance.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("balance").GetInt32());

        var history = await parent.SendAsync(AsChild(HttpMethod.Get, "/api/v1/me/points/history", profileId));
        await Ok(history);
        Assert.Equal("Brave match", (await history.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("items").EnumerateArray().Single().GetProperty("note").GetString());

        await Ok(await parent.SendAsync(AsChild(HttpMethod.Get, "/api/v1/points/rules", profileId)));

        var reply = await parent.SendAsync(AsChild(HttpMethod.Put, "/api/v1/me/today/reply", profileId, new { text = "hi" }));
        Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
        Assert.Equal("PARENT_NOT_ALLOWED", await CodeOf(reply));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await parent.SendAsync(AsChild(HttpMethod.Get, "/api/v1/me/today", profileId))).StatusCode);
    }
}
