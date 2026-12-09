using BeyondMovement.Modules.Finance.Contracts;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Packages.Contracts;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;

namespace BeyondMovement.Api.Notifications;

/// <summary>
/// The notifications raised by things people do — choosing a package, confirming a payment,
/// attending a session, asking for an observation. Each is called by the endpoint after the
/// change has committed, and none of them throws (see <see cref="NotificationPublisher"/>).
/// <para>
/// Dedup keys name the event, so a retried request — a double tap on Mark Paid, a replayed
/// attendance — notifies once.
/// </para>
/// </summary>
/// <para>
/// Callers pass <see cref="CancellationToken.None"/>: the change has committed, so a client that
/// disconnects now must not cost the other person their notification.
/// </para>
public sealed class ActivityNotifications(
    NotificationAudience audience,
    NotificationPublisher publisher,
    IClock clock,
    ILogger<ActivityNotifications> logger)
{
    /// <summary>An athlete chose a package and owes an InstaPay payment: the coach has to confirm it.</summary>
    public async Task PurchaseRequestedAsync(PackagePurchaseResponse purchase, CancellationToken ct)
    {
        await Safely(async () =>
        {
            var athlete = await audience.PersonAsync(purchase.AthleteUserId, ct);
            if (athlete is null) return;

            // Keyed by the choice: changing the pending purchase to another package is a new
            // request the coach should hear about; re-sending the same choice is not.
            await publisher.PublishAsync(new NotificationDraft(
                athlete.CoachId, NotificationType.PurchaseRequested,
                "New package purchase",
                $"{athlete.Name} chose {purchase.PackageName} ({NotificationText.Money(purchase.PriceMinor)}). " +
                "Confirm it once the InstaPay payment arrives.",
                NotificationLinks.AdminPayments, purchase.Id,
                $"purchase:{purchase.Id}:requested:{purchase.PackageOptionId}:{purchase.PriceMinor}"), ct);
        });
    }

    /// <summary>The coach confirmed the athlete's payment; their package is active.</summary>
    public async Task PaymentConfirmedAsync(PackagePurchaseResponse purchase, PurchasedPackageResponse package,
        CancellationToken ct)
    {
        await Safely(() => publisher.PublishAsync(new NotificationDraft(
            purchase.AthleteUserId, NotificationType.PaymentConfirmed,
            "Payment confirmed",
            $"Your {package.Name} package is active — {package.TotalSessions} sessions. Book your next one any time.",
            NotificationLinks.AthleteHome, purchase.Id, $"purchase:{purchase.Id}:paid"), ct));
    }

    /// <summary>The coach nudged an athlete about a pending payment. Once a day at most.</summary>
    public async Task PaymentReminderAsync(PackagePurchaseResponse purchase, CancellationToken ct)
    {
        var day = clock.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await Safely(() => publisher.PublishAsync(new NotificationDraft(
            purchase.AthleteUserId, NotificationType.PaymentReminder,
            "Payment reminder",
            $"Your {purchase.PackageName} package is waiting for your InstaPay payment of " +
            $"{NotificationText.Money(purchase.PriceMinor)}.",
            NotificationLinks.AthleteBuy, purchase.Id, $"purchase:{purchase.Id}:reminder:{day}"), ct));
    }

    /// <summary>
    /// After a session consumed from a package: one left tells the athlete; none left tells the
    /// athlete to renew and the coach that the package is complete (BR-08, BR-09).
    /// </summary>
    public async Task PackageProgressAsync(PurchasedPackageResponse package, CancellationToken ct)
    {
        if (package.RemainingSessions > 1) return;

        await Safely(async () =>
        {
            var athlete = await audience.AthleteByProfileAsync(package.AthleteProfileId, ct);
            if (athlete is null) return;

            var drafts = new List<NotificationDraft>();

            if (package.RemainingSessions == 1)
            {
                drafts.Add(new NotificationDraft(athlete.UserId, NotificationType.OneSessionRemaining,
                    "One session left",
                    $"You have one session left in your {package.Name} package.",
                    NotificationLinks.AthleteHome, package.Id, $"package:{package.Id}:one-left"));
            }
            else
            {
                drafts.Add(new NotificationDraft(athlete.UserId, NotificationType.PackageDepleted,
                    "Time to renew",
                    $"You've used every session in your {package.Name} package. Choose a new package to keep booking.",
                    NotificationLinks.AthleteBuy, package.Id, $"package:{package.Id}:depleted"));

                drafts.Add(new NotificationDraft(athlete.CoachId, NotificationType.PackageDepleted,
                    "Package completed",
                    $"{athlete.Name} has used every session in their {package.Name} package. Renewal needed.",
                    NotificationLinks.AdminAthlete(athlete.UserId), package.Id, $"package:{package.Id}:depleted"));
            }

            await publisher.PublishAsync(drafts, ct);
        });
    }

    /// <summary>An athlete asked the coach to observe them.</summary>
    public async Task ObservationRequestedAsync(ObservationRequest request, CancellationToken ct)
    {
        await Safely(async () =>
        {
            var athlete = await audience.AthleteByProfileAsync(request.AthleteProfileId, ct);
            var coach = await audience.PersonAsync(request.CoachId, ct);
            if (athlete is null || coach is null) return;

            await publisher.PublishAsync(new NotificationDraft(
                coach.UserId, NotificationType.ObservationRequested,
                "Observation requested",
                request.Kind == ObservationKind.Online
                    ? $"{athlete.Name} asked for an online observation {NotificationText.When(request.RequestedStartUtc, coach.TimeZone, clock.UtcNow)}."
                    : $"{athlete.Name} asked you to observe their match {NotificationText.When(request.RequestedStartUtc, coach.TimeZone, clock.UtcNow)} at {request.Location}.",
                NotificationLinks.AdminObservationRequest(request.Id), request.Id,
                $"observation-request:{request.Id}:created"), ct);
        });
    }

    /// <summary>The coach accepted or declined an athlete's observation request.</summary>
    public async Task ObservationResolvedAsync(ObservationRequest request, bool accepted, DateTime? sessionStartUtc,
        CancellationToken ct)
    {
        await Safely(async () =>
        {
            var athlete = await audience.AthleteByProfileAsync(request.AthleteProfileId, ct);
            if (athlete is null) return;

            var body = accepted
                ? $"Your coach will observe you {NotificationText.When(sessionStartUtc ?? request.RequestedStartUtc, athlete.TimeZone, clock.UtcNow)}."
                : "Your coach can't make the observation you asked for. You can request another time.";

            await publisher.PublishAsync(new NotificationDraft(
                athlete.UserId,
                accepted ? NotificationType.ObservationAccepted : NotificationType.ObservationDeclined,
                accepted ? "Observation accepted" : "Observation declined",
                body,
                NotificationLinks.AthleteObservationRequest(request.Id), request.Id,
                $"observation-request:{request.Id}:{(accepted ? "accepted" : "declined")}"), ct);
        });
    }

    // The publisher never throws; this also covers the lookups made before it is called.
    private async Task Safely(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not raise a notification");
        }
    }
}
