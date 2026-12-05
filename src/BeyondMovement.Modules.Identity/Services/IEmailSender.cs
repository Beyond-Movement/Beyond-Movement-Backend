namespace BeyondMovement.Modules.Identity.Services;

/// <summary>
/// One outbound email. Both bodies are always supplied: mail clients that refuse HTML, and
/// screen readers, fall back to <paramref name="TextBody"/>, and a message with no plain-text
/// part scores worse with spam filters.
/// </summary>
public sealed record EmailMessage(string To, string Subject, string HtmlBody, string TextBody);

/// <summary>
/// Outbound email. Implemented in Infrastructure — a real provider in deployment, a console
/// stub locally — so handlers never know which is in use.
/// </summary>
public interface IEmailSender
{
    /// <exception cref="EmailDeliveryException">The provider could not accept the message.</exception>
    Task SendAsync(EmailMessage message, CancellationToken ct = default);
}

/// <summary>
/// The email provider refused or could not be reached. Every transport throws this and nothing
/// else for a failed send, so handlers can decide what a lost email means for their caller
/// without knowing which provider is in use. Cancellation is not a delivery failure and still
/// surfaces as <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class EmailDeliveryException(string message, Exception? inner = null)
    : Exception(message, inner);
