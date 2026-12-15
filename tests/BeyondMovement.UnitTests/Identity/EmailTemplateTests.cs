using BeyondMovement.Modules.Identity.Services;

namespace BeyondMovement.UnitTests.Identity;

public class EmailTemplateTests
{
    private static readonly DateTime Expiry = new(2026, 8, 28, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void An_invitation_carries_the_code_in_both_bodies()
    {
        var message = EmailTemplates.Invitation("athlete@example.com", "MRPZB-AXZYY", Expiry);

        // A client that refuses HTML must still be able to read the code, or the athlete is stuck.
        Assert.Contains("MRPZB-AXZYY", message.HtmlBody);
        Assert.Contains("MRPZB-AXZYY", message.TextBody);
    }

    [Fact]
    public void An_invitation_states_when_it_expires()
    {
        var message = EmailTemplates.Invitation("athlete@example.com", "MRPZB-AXZYY", Expiry);

        Assert.Contains("28 August 2026", message.HtmlBody);
        Assert.Contains("28 August 2026", message.TextBody);
    }

    [Fact]
    public void A_resend_says_the_previous_code_is_dead()
    {
        var resend = EmailTemplates.Invitation("athlete@example.com", "NEWCO-DE123", Expiry, isResend: true);

        // Otherwise the recipient has two codes in their inbox and no way to tell which works.
        Assert.Contains("no longer works", resend.TextBody);
        Assert.NotEqual(
            EmailTemplates.Invitation("athlete@example.com", "NEWCO-DE123", Expiry).Subject,
            resend.Subject);
    }

    [Fact]
    public void A_password_reset_carries_the_link_and_its_lifetime()
    {
        const string link = "beyondmovement://reset-password?token=abc123%3D";

        var message = EmailTemplates.PasswordReset("athlete@example.com", link, 1);

        Assert.Contains(link, message.TextBody);
        Assert.Contains("1 hour", message.TextBody);
        Assert.Contains("1 hour", message.HtmlBody);
    }

    [Fact]
    public void A_password_reset_tells_the_reader_what_to_do_if_they_did_not_ask_for_it()
    {
        var message = EmailTemplates.PasswordReset("athlete@example.com", "beyondmovement://x", 1);

        // Someone who did not request a reset should be reassured, not alarmed into acting.
        Assert.Contains("did not request", message.TextBody);
        Assert.Contains("did not request", message.HtmlBody);
    }

    [Fact]
    public void Both_bodies_are_always_present()
    {
        EmailMessage[] messages =
        [
            EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry),
            EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry, isResend: true),
            EmailTemplates.PasswordReset("a@example.com", "beyondmovement://x", 1)
        ];

        foreach (var message in messages)
        {
            // A message with no plain-text part scores worse with spam filters.
            Assert.False(string.IsNullOrWhiteSpace(message.HtmlBody));
            Assert.False(string.IsNullOrWhiteSpace(message.TextBody));
            Assert.False(string.IsNullOrWhiteSpace(message.Subject));
            Assert.Contains("<!DOCTYPE html>", message.HtmlBody);
            Assert.DoesNotContain("<table", message.TextBody);
        }
    }

    [Fact]
    public void With_no_logo_configured_the_masthead_is_type_not_an_image()
    {
        var message = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry);

        Assert.DoesNotContain("<img", message.HtmlBody);
        Assert.Contains("Beyond Movement", message.HtmlBody);
    }

    [Fact]
    public void Brand_fonts_always_fall_back_to_a_system_font()
    {
        // Every email links Nanno's brand fonts, which only Apple Mail loads. Every other
        // client strips the stylesheet, so each font stack must end in a font they all have.
        foreach (var message in AllKinds())
        {
            Assert.Contains("'MuseoModerno',Arial,sans-serif", message.HtmlBody);
            Assert.Contains("'Quicksand',Arial,sans-serif", message.HtmlBody);
            Assert.DoesNotContain("font-family:Arial,Helvetica", message.HtmlBody);
        }
    }

    [Fact]
    public void Every_email_wears_the_same_frame()
    {
        // The client asked for one look: the invitation's palette, masthead and footer
        // everywhere, rather than a first email that looks unlike the rest.
        foreach (var message in AllKinds())
        {
            Assert.Contains("#3e4da1", message.HtmlBody);              // Nanno's blue
            Assert.Contains("MENTAL PERFORMANCE COACHING", message.HtmlBody);
            Assert.Contains("@beyondmovementbyn", message.HtmlBody);
            Assert.StartsWith("BEYOND MOVEMENT - Mental performance coaching", message.TextBody);
        }
    }

    [Fact]
    public void A_notification_email_links_to_the_screen_only_when_the_app_address_is_known()
    {
        var linked = EmailTemplates.Notification("a@example.com", "Payment confirmed", "Your package is active.",
            "https://app.beyondmovementbyn.com/athlete");
        var unlinked = EmailTemplates.Notification("a@example.com", "Payment confirmed", "Your package is active.", null);

        Assert.Contains("href=\"https://app.beyondmovementbyn.com/athlete\"", linked.HtmlBody);
        Assert.Contains("https://app.beyondmovementbyn.com/athlete", linked.TextBody);
        Assert.DoesNotContain("Open the app", unlinked.HtmlBody);
        Assert.Equal("Payment confirmed", linked.Subject);
        Assert.Contains("Profile > Notifications", linked.TextBody);
    }

    private static EmailMessage[] AllKinds() =>
    [
        EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry),
        EmailTemplates.PasswordReset("a@example.com", "beyondmovement://x", 1),
        EmailTemplates.Notification("a@example.com", "Payment confirmed", "Your package is active.", null)
    ];

    [Fact]
    public void A_configured_logo_is_referenced_by_url_with_explicit_dimensions()
    {
        const string logo = "https://api.beyondmovement.com/brand/logo.png";

        var message = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry, branding: new EmailBranding(LogoUrl: logo));

        Assert.Contains(logo, message.HtmlBody);

        // Explicit width and height stop Outlook reflowing the masthead before the image loads,
        // and alt text carries the brand when images are switched off.
        Assert.Contains("width=\"120\"", message.HtmlBody);
        Assert.Contains("height=\"120\"", message.HtmlBody);
        Assert.Contains("alt=\"Beyond Movement\"", message.HtmlBody);
    }

    [Fact]
    public void The_plain_text_body_never_depends_on_the_logo()
    {
        var withLogo = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry,
            branding: new EmailBranding(LogoUrl: "https://api.beyondmovement.com/brand/logo.png"));
        var without = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry);

        // Whatever happens to the image, the code still has to reach the reader.
        Assert.Equal(without.TextBody, withLogo.TextBody);
        Assert.Contains("CODE1-CODE2", withLogo.TextBody);
    }

    [Fact]
    public void Without_an_app_address_the_invitation_links_to_no_app()
    {
        var message = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry);

        // A link to an app address that is not configured reads as broken.
        Assert.DoesNotContain("Open the app</a>", message.HtmlBody);
        Assert.DoesNotContain("http", message.TextBody);
    }

    [Fact]
    public void With_an_app_address_the_invitation_opens_the_app()
    {
        var message = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry,
            branding: new EmailBranding(AppUrl: "https://app.beyondmovementbyn.com/"));

        // The app is a website: the athlete taps the button, then "Enter invitation code".
        const string link = "https://app.beyondmovementbyn.com";
        Assert.Contains($"href=\"{link}\"", message.HtmlBody);
        Assert.Contains(link, message.TextBody);
        Assert.Contains("Tap <strong>Open the app</strong> below.", message.HtmlBody);
        Assert.DoesNotContain("Download", message.HtmlBody);

        // Installing comes from the browser, so both phones are told where to find it.
        foreach (var body in new[] { message.HtmlBody, message.TextBody })
        {
            Assert.Contains("Add to Home Screen", body);
            Assert.Contains("Install app", body);
        }
    }

    [Fact]
    public void No_postal_address_is_invented_for_the_footer()
    {
        var message = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry);

        // An address in a footer is a factual claim about a real organisation. Until the
        // business supplies one, the footer carries none rather than a plausible fake.
        Assert.DoesNotContain("Rue", message.HtmlBody);
        Assert.DoesNotContain("France", message.HtmlBody);
    }

    [Fact]
    public void A_configured_postal_address_appears_in_both_bodies()
    {
        const string address = "1 Example Street, Cairo, Egypt";

        var message = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry,
            branding: new EmailBranding(PostalAddress: address));

        Assert.Contains(address, message.HtmlBody);
        Assert.Contains(address, message.TextBody);
    }

    [Fact]
    public void The_invitation_promises_nothing_the_product_does_not_do()
    {
        var message = EmailTemplates.Invitation("a@example.com", "CODE1-CODE2", Expiry);

        // Feature claims belong in the product specification first. An email that advertises
        // screens the app does not have is a promise the athlete arrives expecting.
        foreach (var claim in new[] { "check-in", "routine", "Unsubscribe" })
            Assert.DoesNotContain(claim, message.HtmlBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_athletes_invitation_keeps_its_wording_and_a_parents_names_the_child()
    {
        var athlete = EmailTemplates.Invitation("a@example.com", "ABCDE-FGHIJ", new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal("Welcome to Beyond Movement", athlete.Subject);
        Assert.Contains("<strong>Beyond Movement</strong> is all that happens beyond the court", athlete.HtmlBody);
        Assert.Contains("Your mental journey starts here.", athlete.HtmlBody);
        Assert.DoesNotContain("parent", athlete.HtmlBody, StringComparison.OrdinalIgnoreCase);

        var parent = EmailTemplates.Invitation("p@example.com", "ABCDE-FGHIJ", new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc),
            parentOf: "Zeina");
        Assert.Equal("You're invited to Beyond Movement as Zeina's parent", parent.Subject);
        Assert.Contains("You've been added as Zeina's parent.", parent.TextBody);
    }
}
