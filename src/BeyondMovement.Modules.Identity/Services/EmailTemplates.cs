using System.Net;

namespace BeyondMovement.Modules.Identity.Services;

/// <summary>
/// The wording and markup of every email this module sends, in one place so copy can be
/// reviewed without reading handler code.
/// <para>
/// Email HTML is not web HTML. Layout is table-based with inline styles because Outlook
/// renders through Word and ignores most of a stylesheet; widths are fixed and repeated as
/// attributes; <c>mso-line-height-rule</c> appears wherever line height matters. The only
/// stylesheet is a small media query, which clients that ignore it simply fall back from.
/// </para>
/// </summary>
public static class EmailTemplates
{
    // Read off the logo: royal blue wordmark on a pale yellow disc.
    private const string Brand = "#3b4cb8";
    private const string BrandTint = "#f7f2ad";
    private const string Ink = "#201e1d";
    private const string Body = "#4a4745";
    private const string Muted = "#6b6764";
    private const string Rule = "#cfcdc9";
    private const string Surface = "#f3f2f2";
    private const string Canvas = "#e8e7e4";
    private const string FooterInk = "#dcdff6";

    private const int LogoPixels = 104;

    // The invitation is Nanno's own design, a standalone page rather than the shared wrapper:
    // her palette, brand fonts (Apple Mail loads them; Gmail and Outlook fall back to Arial),
    // her sign-off, and a reply-to footer instead of "do not reply".
    private const string InviteBlue = "#3e4da1";
    private const string InviteSky = "#d5effa";
    private const string InviteCanvas = "#eef6fb";
    private const string InviteYellow = "#fdf6b0";
    private const string InvitePink = "#d55cd5";
    private const string InviteMuted = "#6b70a0";
    private const int InviteLogoPixels = 120;
    private const string HeadingFont = "'MuseoModerno',Arial,sans-serif";
    private const string BodyFont = "'Quicksand',Arial,sans-serif";

    public static EmailMessage Invitation(
        string to,
        string code,
        DateTime expiresAtUtc,
        bool isResend = false,
        EmailBranding? branding = null)
    {
        branding ??= EmailBranding.None;

        var subject = isResend
            ? "Your new Beyond Movement invitation code"
            : "Welcome to Beyond Movement";
        var preheader = isResend
            ? "Your new invitation code is inside. Any earlier code no longer works."
            : "Your mental journey starts here. Your invitation code is inside.";
        var expiry = expiresAtUtc.ToString("d MMMM yyyy");

        // The app is a website now: with its address configured the first step and the button
        // open it, on the sign-in screen where "Enter invitation code" is step 2. Without one
        // there is nothing truthful to link to.
        var appLink = string.IsNullOrWhiteSpace(branding.AppUrl)
            ? null
            : branding.AppUrl.TrimEnd('/');
        var firstStep = appLink is null
            ? "Open the <strong>Beyond Movement</strong> app."
            : "Tap <strong>Open the app</strong> below.";

        var resendNote = isResend
            ? $"""<p class="body" style="margin:18px 0 0;font-family:{BodyFont};font-weight:700;font-size:16px;line-height:1.6;color:{InvitePink};">Here is your new code. Any code you received earlier no longer works.</p>"""
            : string.Empty;

        var masthead = string.IsNullOrWhiteSpace(branding.LogoUrl)
            ? $"""<p class="heading" style="margin:0;font-family:{HeadingFont};font-weight:800;font-size:30px;color:{InviteBlue};">Beyond Movement</p>"""
            : $"""<img src="{Encode(branding.LogoUrl)}" width="{InviteLogoPixels}" height="{InviteLogoPixels}" alt="Beyond Movement" style="width:{InviteLogoPixels}px;height:{InviteLogoPixels}px;">""";

        var button = appLink is null ? string.Empty : $$"""
              <tr><td align="center" style="padding:30px 44px 0;">
                <table role="presentation" cellpadding="0" cellspacing="0">
                  <tr><td align="center" style="background:{{InviteBlue}};border-radius:999px;">
                    <a href="{{Encode(appLink)}}" style="display:inline-block;padding:16px 34px;font-family:{{BodyFont}};font-weight:700;font-size:17px;color:{{InviteYellow}};text-decoration:none;">Open the app</a>
                  </td></tr>
                </table>
              </td></tr>
            """;

        // The app installs from the browser, not a store, and each phone hides that in a
        // different menu - so the email says where, for both.
        var installTips = appLink is null ? string.Empty : $$"""
              <tr><td class="pad" style="padding:30px 44px 0;">
                <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:{{InviteCanvas}};border-radius:18px;">
                  <tr><td align="center" style="padding:20px 22px;text-align:center;">
                    <p class="body" style="margin:0 0 10px;font-family:{{BodyFont}};font-weight:700;font-size:13px;letter-spacing:3px;color:{{InvitePink}};">KEEP THE APP ON YOUR PHONE</p>
                    <p class="body" style="margin:0 0 8px;font-family:{{BodyFont}};font-weight:500;font-size:15px;line-height:1.55;color:{{InviteBlue}};"><strong>iPhone:</strong> open the link in Safari, tap <strong>Share</strong>, then <strong>Add to Home Screen</strong>.</p>
                    <p class="body" style="margin:0;font-family:{{BodyFont}};font-weight:500;font-size:15px;line-height:1.55;color:{{InviteBlue}};"><strong>Android:</strong> open the link in Chrome, tap the <strong>&#8942;</strong> menu, then <strong>Add to Home screen</strong> or <strong>Install app</strong>.</p>
                  </td></tr>
                </table>
              </td></tr>
            """;
        var textInstallTips = appLink is null ? string.Empty : """

            Keep the app on your phone
            - iPhone: open the link in Safari, tap Share, then Add to Home Screen.
            - Android: open the link in Chrome, tap the menu (three dots), then Add to Home screen or Install app.
            """;

        var address = string.IsNullOrWhiteSpace(branding.PostalAddress)
            ? string.Empty
            : $"<br>{Encode(branding.PostalAddress)}";

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en" xmlns="http://www.w3.org/1999/xhtml">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="x-apple-disable-message-reformatting">
            <meta name="color-scheme" content="light">
            <meta name="supported-color-schemes" content="light">
            <title>{{Encode(subject)}}</title>
            <link href="https://fonts.googleapis.com/css2?family=MuseoModerno:wght@800&family=Quicksand:wght@500;700&display=swap" rel="stylesheet">
            <style>
              body { margin:0; padding:0; background:{{InviteCanvas}}; }
              table { border-collapse:collapse; }
              img { border:0; display:block; }
              a { color:{{InviteBlue}}; }
              @media (max-width:620px) {
                .container { width:100% !important; }
                .pad { padding-left:24px !important; padding-right:24px !important; }
                .h1 { font-size:30px !important; }
                .code { font-size:30px !important; letter-spacing:2px !important; }
              }
            </style>
            </head>
            <body style="margin:0;padding:0;background:{{InviteCanvas}};">
            <div style="display:none;max-height:0;overflow:hidden;">{{Encode(preheader)}}</div>

            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:{{InviteCanvas}};">
            <tr><td align="center" style="padding:24px 12px;">

            <table role="presentation" class="container" width="600" cellpadding="0" cellspacing="0" style="width:600px;background:#ffffff;border-radius:16px;overflow:hidden;">

              <tr><td align="center" style="background:{{InviteSky}};padding:36px 40px;">
                {{masthead}}
                <p class="body" style="margin:14px 0 0;font-family:{{BodyFont}};font-weight:700;font-size:13px;letter-spacing:3px;color:{{InviteBlue}};">MENTAL PERFORMANCE COACHING</p>
              </td></tr>

              <tr><td class="pad" style="padding:40px 44px 0;">
                <h1 class="heading h1" style="margin:0;font-family:{{HeadingFont}};font-weight:800;font-size:36px;line-height:1.15;color:{{InviteBlue}};">Welcome to the team &#128155;</h1>
                {{resendNote}}
                <p class="body" style="margin:18px 0 0;font-family:{{BodyFont}};font-weight:500;font-size:17px;line-height:1.65;color:{{InviteBlue}};">The person, the mind: everything beyond the physical that makes an athlete whole. <strong>Beyond Movement</strong> is all that happens beyond the court, beyond any form of movement.</p>
                <p class="heading" style="margin:18px 0 0;font-family:{{HeadingFont}};font-weight:800;font-size:24px;line-height:1.2;color:{{InviteBlue}};">Your mental journey starts here.</p>
              </td></tr>

              <tr><td class="pad" style="padding:30px 44px 0;">
                <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:{{InviteYellow}};border-radius:18px;">
                  <tr><td align="center" style="padding:22px 20px;">
                    <p class="body" style="margin:0;font-family:{{BodyFont}};font-weight:700;font-size:13px;letter-spacing:3px;color:{{InvitePink}};">YOUR INVITATION CODE</p>
                    <p class="body code" style="margin:6px 0 0;font-family:{{BodyFont}};font-weight:700;font-size:38px;letter-spacing:4px;color:{{InviteBlue}};">{{Encode(code)}}</p>
                  </td></tr>
                </table>
                <p class="body" style="margin:10px 0 0;text-align:center;font-family:{{BodyFont}};font-weight:500;font-size:14px;color:{{InviteMuted}};">Works once &middot; Expires {{Encode(expiry)}}</p>
              </td></tr>

              <tr><td class="pad" style="padding:34px 44px 0;">
                <h2 class="heading" style="margin:0 0 14px;font-family:{{HeadingFont}};font-weight:800;font-size:24px;color:{{InviteBlue}};">Getting started</h2>
                <table role="presentation" cellpadding="0" cellspacing="0">
                  {{InviteStep("1", firstStep)}}
                  <tr><td colspan="2" height="14" style="height:14px;line-height:14px;font-size:0;">&nbsp;</td></tr>
                  {{InviteStep("2", "Tap <strong>Enter invitation code</strong>.")}}
                  <tr><td colspan="2" height="14" style="height:14px;line-height:14px;font-size:0;">&nbsp;</td></tr>
                  {{InviteStep("3", "Type your code and set up your profile.")}}
                </table>
              </td></tr>
            {{button}}
            {{installTips}}
              <tr><td class="pad" style="padding:30px 44px 36px;">
                <p class="body" style="margin:0;font-family:{{BodyFont}};font-weight:500;font-size:16px;line-height:1.6;color:{{InviteBlue}};">I can't wait to start this journey with you. See you in our first session!</p>
                <p class="heading" style="margin:10px 0 0;font-family:{{HeadingFont}};font-weight:800;font-size:22px;color:{{InviteBlue}};">Nanno</p>
              </td></tr>

              <tr><td align="center" style="background:{{InviteBlue}};padding:22px 20px;">
                <p class="body" style="margin:0;font-family:{{BodyFont}};font-weight:500;font-size:13px;line-height:1.6;color:{{InviteSky}};">
                  <a href="https://www.instagram.com/beyondmovementbyn" style="color:{{InviteSky}};text-decoration:none;">@beyondmovementbyn</a> &middot; Questions? Just reply to this email.{{address}}
                </p>
              </td></tr>

            </table>
            </td></tr>
            </table>
            </body>
            </html>
            """;

        var textFirstStep = appLink is null
            ? "1. Open the Beyond Movement app."
            : $"1. Open the app: {appLink}";
        var text = $"""
            BEYOND MOVEMENT - Mental performance coaching

            Welcome to the team!
            {(isResend ? "\nHere is your new code. Any code you received earlier no longer works.\n" : string.Empty)}
            The person, the mind: everything beyond the physical that makes an athlete whole. Beyond Movement is all that happens beyond the court, beyond any form of movement.

            Your mental journey starts here.

            Your invitation code: {code}
            Works once. Expires {expiry}.

            Getting started
            {textFirstStep}
            2. Tap "Enter invitation code".
            3. Type your code and set up your profile.{textInstallTips}

            I can't wait to start this journey with you. See you in our first session!
            Nanno

            --
            @beyondmovementbyn on Instagram. Questions? Just reply to this email.{(string.IsNullOrWhiteSpace(branding.PostalAddress) ? string.Empty : "\n" + branding.PostalAddress)}
            """;

        return new EmailMessage(to, subject, html, text);
    }

    private static string InviteStep(string number, string text) => $"""
                  <tr>
                    <td width="38" height="38" align="center" style="width:38px;height:38px;background:{InvitePink};border-radius:19px;font-family:{BodyFont};font-weight:700;font-size:18px;color:#ffffff;">{number}</td>
                    <td class="body" style="padding:0 0 0 16px;font-family:{BodyFont};font-weight:500;font-size:17px;color:{InviteBlue};">{text}</td>
                  </tr>
        """;

    public static EmailMessage PasswordReset(
        string to, string link, int lifetimeHours, EmailBranding? branding = null)
    {
        branding ??= EmailBranding.None;

        const string subject = "Reset your Beyond Movement password";
        var hours = lifetimeHours == 1 ? "1 hour" : $"{lifetimeHours} hours";

        var content = $$"""
              <tr>
                <td class="px" style="padding:44px 40px 0 40px;">
                  <h1 class="h1" style="margin:0;font-family:Arial,Helvetica,sans-serif;font-size:38px;line-height:42px;mso-line-height-rule:exactly;letter-spacing:-1px;color:{{Ink}};font-weight:bold;">Reset your password.</h1>
                  <p style="margin:20px 0 0 0;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:26px;mso-line-height-rule:exactly;color:{{Body}};">We received a request to set a new password on your Beyond Movement account.</p>
                </td>
              </tr>

            {{ActionButton(link, "Set a new password")}}

              <tr>
                <td class="px" style="padding:28px 40px 0 40px;">
                  <p style="margin:0;font-family:Arial,Helvetica,sans-serif;font-size:13px;line-height:20px;mso-line-height-rule:exactly;color:{{Muted}};">Works once &middot; Expires in <strong style="color:{{Ink}};">{{hours}}</strong></p>
                  <p style="margin:16px 0 0 0;font-family:Arial,Helvetica,sans-serif;font-size:13px;line-height:20px;mso-line-height-rule:exactly;color:{{Muted}};">If the button does not open the app, copy this address into your phone's browser:</p>
                  <p style="margin:6px 0 0 0;font-family:'Courier New',Courier,monospace;font-size:12px;line-height:20px;mso-line-height-rule:exactly;color:{{Muted}};word-break:break-all;">{{Encode(link)}}</p>
                </td>
              </tr>

              <tr>
                <td class="px" style="padding:36px 40px 40px 40px;">
                  <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="width:100%;">
                    <tr>
                      <td style="background-color:{{Canvas}};padding:18px 20px;font-family:Arial,Helvetica,sans-serif;font-size:13px;line-height:20px;mso-line-height-rule:exactly;color:{{Body}};"><strong style="color:{{Ink}};">If you did not request this, ignore this email.</strong> Your password will not change, and nobody can use the link without access to this inbox.</td>
                    </tr>
                  </table>
                </td>
              </tr>
            """;

        var text = $"""
            We received a request to set a new password on your Beyond Movement account.

            Open this link on your phone:
            {link}

            Works once. Expires in {hours}.

            If you did not request this, ignore this email. Your password will not change, and
            nobody can use the link without access to this inbox.
            """;

        return new EmailMessage(to, subject, Wrap("Set a new Beyond Movement password.", content, branding), WrapText(text, branding));
    }

    /// <summary>
    /// An in-app notification, also sent by email — only the important ones: a package nearly or
    /// fully used, a payment reminder or confirmation, and a purchase waiting for the coach.
    /// <para>
    /// <paramref name="appLink"/> is the absolute address of the related screen, or null when no
    /// app address is configured; then the email says what happened and links nowhere, because a
    /// button to an unconfigured address reads as broken.
    /// </para>
    /// </summary>
    public static EmailMessage Notification(
        string to, string title, string body, string? appLink, EmailBranding? branding = null)
    {
        branding ??= EmailBranding.None;

        var button = appLink is null ? string.Empty : ActionButton(appLink, "Open the app");

        var content = $$"""
              <tr>
                <td class="px" style="padding:44px 40px 0 40px;">
                  <h1 class="h1" style="margin:0;font-family:Arial,Helvetica,sans-serif;font-size:32px;line-height:38px;mso-line-height-rule:exactly;letter-spacing:-1px;color:{{Ink}};font-weight:bold;">{{Encode(title)}}</h1>
                  <p style="margin:20px 0 0 0;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:26px;mso-line-height-rule:exactly;color:{{Body}};">{{Encode(body)}}</p>
                </td>
              </tr>

            {{button}}

              <tr>
                <td class="px" style="padding:36px 40px 40px 40px;">
                  <p style="margin:0;font-family:Arial,Helvetica,sans-serif;font-size:13px;line-height:20px;mso-line-height-rule:exactly;color:{{Muted}};">You can turn these emails off in the app: Profile &rarr; Notifications.</p>
                </td>
              </tr>
            """;

        var open = appLink is null ? string.Empty : $"\n\nOpen the app:\n{appLink}";

        var text = $"""
            {title}

            {body}{open}

            You can turn these emails off in the app: Profile > Notifications.
            """;

        return new EmailMessage(to, title, Wrap(body, content, branding), WrapText(text, branding));
    }

    // ---------------------------------------------------------------- pieces

    /// <summary>
    /// The masthead. An image when a hosted logo is configured, the wordmark set as type
    /// otherwise &mdash; which is also what shows when a recipient blocks images, the default
    /// in several clients.
    /// </summary>
    private static string Masthead(string? logoUrl) =>
        string.IsNullOrWhiteSpace(logoUrl)
            ? $"""
                         <td valign="middle" style="font-family:Arial,Helvetica,sans-serif;font-size:26px;line-height:30px;mso-line-height-rule:exactly;letter-spacing:1px;color:{BrandTint};font-weight:bold;">Beyond Movement</td>
               """
            : $"""
                         <td width="{LogoPixels}" valign="middle" style="width:{LogoPixels}px;padding:0 20px 0 0;">
                           <img src="{Encode(logoUrl)}" width="{LogoPixels}" height="{LogoPixels}" alt="Beyond Movement" style="display:block;border:0;outline:none;text-decoration:none;width:{LogoPixels}px;height:{LogoPixels}px;">
                         </td>
                         <td valign="middle" style="font-family:Arial,Helvetica,sans-serif;font-size:20px;line-height:20px;mso-line-height-rule:exactly;letter-spacing:3px;text-transform:uppercase;color:{BrandTint};font-weight:bold;">Mental performance<br>coaching</td>
               """;

    /// <summary>
    /// Used by the password reset, where the link is the entire purpose of the message, and by
    /// notification emails when an app address is configured. The invitation deliberately has no button: the code is what the athlete needs, and a
    /// button pointing at a domain that does not resolve reads as broken, or as phishing.
    /// </summary>
    private static string ActionButton(string url, string label) =>
        $"""
                 <tr>
                   <td class="px" style="padding:28px 40px 0 40px;">
                     <table role="presentation" cellpadding="0" cellspacing="0" border="0">
                       <tr>
                         <td bgcolor="{Brand}" style="background-color:{Brand};padding:16px 28px;">
                           <a href="{Encode(url)}" style="display:block;white-space:nowrap;font-family:Arial,Helvetica,sans-serif;font-size:15px;line-height:18px;mso-line-height-rule:exactly;letter-spacing:1px;text-transform:uppercase;font-weight:bold;color:{BrandTint};text-decoration:none;">{label} &rarr;</a>
                         </td>
                       </tr>
                     </table>
                   </td>
                 </tr>
               """;

    private static string Step(string number, string text) =>
        $"""
             <tr>
               <td width="44" valign="top" style="width:44px;padding:18px 0;font-family:Arial,Helvetica,sans-serif;font-size:13px;line-height:20px;mso-line-height-rule:exactly;color:{Brand};font-weight:bold;">{number}</td>
               <td valign="top" style="padding:18px 0;font-family:Arial,Helvetica,sans-serif;font-size:15px;line-height:22px;mso-line-height-rule:exactly;color:{Ink};">{text}</td>
             </tr>
         """;

    private static string Divider() =>
        $"""<tr><td colspan="2" style="border-top:1px solid {Rule};font-size:0;line-height:0;">&nbsp;</td></tr>""";

    private static string Footer(EmailBranding branding)
    {
        var address = string.IsNullOrWhiteSpace(branding.PostalAddress)
            ? string.Empty
            : $"<br>{Encode(branding.PostalAddress)}";

        return $"""
                  <tr>
                    <td class="px" style="background-color:{Brand};padding:28px 40px;">
                      <p style="margin:0 0 6px 0;font-family:Arial,Helvetica,sans-serif;font-size:12px;line-height:20px;mso-line-height-rule:exactly;letter-spacing:2px;text-transform:uppercase;color:{BrandTint};font-weight:bold;">Beyond Movement</p>
                      <p style="margin:0;font-family:Arial,Helvetica,sans-serif;font-size:12px;line-height:20px;mso-line-height-rule:exactly;color:{FooterInk};">Sent by Beyond Movement. Please do not reply to this message.{address}</p>
                    </td>
                  </tr>
                """;
    }

    /// <summary>The shared frame: preheader, masthead, content, footer.</summary>
    private static string Wrap(string preheader, string content, EmailBranding branding) =>
        $$"""
          <!DOCTYPE html>
          <html lang="en">
          <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <meta name="color-scheme" content="light dark">
          <meta name="supported-color-schemes" content="light dark">
          <title>Beyond Movement</title>
          <!--[if mso]>
          <style>body,table,td,a{font-family:Arial,Helvetica,sans-serif !important;}</style>
          <![endif]-->
          <style>
            @media only screen and (max-width:620px){
              .px{padding-left:24px !important;padding-right:24px !important;}
              .h1{font-size:30px !important;line-height:34px !important;}
              .code{font-size:26px !important;letter-spacing:4px !important;}
            }
          </style>
          </head>
          <body style="margin:0;padding:0;background-color:{{Canvas}};">
          <span style="display:none;font-size:1px;color:{{Canvas}};line-height:1px;max-height:0;max-width:0;opacity:0;overflow:hidden;">{{Encode(preheader)}}</span>

          <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="background-color:{{Canvas}};">
          <tr><td align="center" style="padding:32px 12px;">

          <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="600" style="width:600px;max-width:600px;background-color:{{Surface}};">

            <tr>
              <td class="px" style="background-color:{{Brand}};padding:36px 40px 32px 40px;">
                <table role="presentation" cellpadding="0" cellspacing="0" border="0" width="100%" style="width:100%;">
                  <tr>
          {{Masthead(branding.LogoUrl)}}
                  </tr>
                </table>
              </td>
            </tr>

          {{content}}

          {{Footer(branding)}}

          </table>

          </td></tr>
          </table>

          </body>
          </html>
          """;

    private static string WrapText(string content, EmailBranding branding)
    {
        var address = string.IsNullOrWhiteSpace(branding.PostalAddress)
            ? string.Empty
            : $"\n{branding.PostalAddress}";

        return $"""
            BEYOND MOVEMENT - Mental performance coaching

            {content}

            --
            Sent by Beyond Movement. Please do not reply to this message.{address}
            """;
    }

    // Codes and links are generated server-side, but encoding is not conditional on trust.
    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
