using BeyondMovement.Api.Parents;
﻿using BeyondMovement.Api.Points;
using BeyondMovement.Api.Quotes;
using BeyondMovement.Api.Reports;
using BeyondMovement.Api.Attendance;
using BeyondMovement.Api.Chat;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Infrastructure.Push;
using BeyondMovement.Modules.Chat.Persistence;
using BeyondMovement.Modules.Notifications.Features;
using BeyondMovement.Modules.Notifications.Persistence;
using BeyondMovement.Api.Authentication;
using BeyondMovement.Api.Endpoints;
using BeyondMovement.Api.Scheduling;
using BeyondMovement.Api;
using BeyondMovement.Api.Athletes;
using BeyondMovement.Api.Packages;
using BeyondMovement.Modules.Athletes.Features;
using BeyondMovement.Modules.Packages.Features;
using BeyondMovement.Modules.Packages.Persistence;
using BeyondMovement.Api.Middleware;
using BeyondMovement.Modules.Identity.Features.AccountStatus;
using BeyondMovement.Api.OpenApi;
using BeyondMovement.Api.Operations;
using BeyondMovement.Modules.Athletes.Persistence;
using BeyondMovement.Modules.Identity.Features.Invitations;
using BeyondMovement.Modules.Identity.Features.Register;
using BeyondMovement.Api.Seeding;
using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Auditing;
using BeyondMovement.Infrastructure.Email;
using BeyondMovement.Infrastructure.Google;
using BeyondMovement.Infrastructure.Calendly;
using BeyondMovement.Infrastructure.Storage;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Identity.Features.ChangePassword;
using BeyondMovement.Modules.Identity.Features.CurrentUser;
using BeyondMovement.Modules.Identity.Features.ForgotPassword;
using BeyondMovement.Modules.Identity.Features.GoogleSignIn;
using BeyondMovement.Modules.Identity.Features.Login;
using BeyondMovement.Modules.Identity.Features.Logout;
using BeyondMovement.Modules.Identity.Features.Profile;
using BeyondMovement.Modules.Identity.Features.TimeZone;
using BeyondMovement.Api.Dashboard;
using BeyondMovement.Api.Finance;
using BeyondMovement.Modules.Finance.Features;
using BeyondMovement.Modules.Finance.Payments;
using BeyondMovement.Modules.Finance.Persistence;
using BeyondMovement.Modules.Identity.Features.Refresh;
using BeyondMovement.Modules.Identity.Features.ResetPassword;
using BeyondMovement.Modules.Identity.Persistence;
using BeyondMovement.Modules.Identity.Services;
using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Features;
using BeyondMovement.Modules.Scheduling.Persistence;
using BeyondMovement.SharedKernel;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Scalar.AspNetCore;
using Serilog;
using Hangfire;
using Hangfire.PostgreSql;

var builder = WebApplication.CreateBuilder(args);

// --- logging -------------------------------------------------------------
builder.Host.UseSerilog((context, config) =>
    config.ReadFrom.Configuration(context.Configuration)
          .Enrich.FromLogContext()
          .WriteTo.Console());

// --- database ------------------------------------------------------------
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));

// Modules depend on their own DbContext abstraction, never on AppDbContext directly.
// Behind API Gateway every request arrives from its VPC link; this recovers the caller's
// address from X-Forwarded-For for the trusted networks only (ForwardedHeaders:KnownNetworks).
builder.Services.AddClientAddress();

builder.Services.AddScoped<IIdentityDbContext>(sp => sp.GetRequiredService<AppDbContext>());

builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddScoped<IAuditLogger, AuditLogger>();

// Enums travel as their names ("Admin", "Active"), never as integers, so the contract
// advertises exact values the client can switch on.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// --- identity module -----------------------------------------------------
// Validated at startup, not on first use. Without this the app boots happily and then
// returns 500 for every request - including anonymous ones - because the authentication
// handler cannot build its options. Failing here says exactly what is missing.
builder.Services.AddOptions<JwtOptions>()
    .Bind(builder.Configuration.GetSection(JwtOptions.SectionName))
    .Validate(o => !string.IsNullOrWhiteSpace(o.SigningKey),
        "Jwt:SigningKey is not configured. Set it with: dotnet user-secrets set " +
        "\"Jwt:SigningKey\" \"<64+ character value>\" --project src/BeyondMovement.Api")
    .Validate(o => string.IsNullOrWhiteSpace(o.SigningKey) || Encoding.UTF8.GetByteCount(o.SigningKey) >= 32,
        "Jwt:SigningKey must be at least 32 bytes, or HMAC-SHA256 signing fails with IDX10720.")
    .ValidateOnStart();
builder.Services.Configure<GoogleOptions>(builder.Configuration.GetSection(GoogleOptions.SectionName));

// Only the vetted password-hashing part of ASP.NET Core Identity is used, not the full stack.
builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();

builder.Services.AddSingleton<ITokenService, TokenService>();
builder.Services.AddSingleton<IGoogleTokenValidator, GoogleTokenValidator>();

// --- email ---------------------------------------------------------------
// Outside Development a real transport is required. The console fallback writes invitation codes
// and reset links into the logs, which in a deployment means CloudWatch, not a developer's terminal.
builder.Services.AddOptions<EmailOptions>()
    .Bind(builder.Configuration.GetSection(EmailOptions.SectionName))
    .Validate<IHostEnvironment>((o, env) => env.IsDevelopment() || o.PostmarkConfigured || o.SmtpConfigured,
        "No email transport is configured. Outside Development set Email__FromAddress plus either " +
        "Email__Smtp__Host (with Port, UseSsl, Username, Password - e.g. Amazon SES) or " +
        "Email__Postmark__ServerToken. Without one, invitation codes and reset links would be " +
        "written to the logs instead of sent.")
    .ValidateOnStart();
builder.Services.Configure<EmailBrandingOptions>(
    builder.Configuration.GetSection(EmailBrandingOptions.SectionName));

var emailOptions = builder.Configuration.GetSection(EmailOptions.SectionName).Get<EmailOptions>() ?? new();

// Postmark first, then SMTP (Amazon SES in production, a mail catcher locally), then the console,
// which only Development may reach (validated above). The app says at startup which one it chose.
if (emailOptions.PostmarkConfigured)
{
    // Typed client: pooled connections and a sane timeout, rather than a new socket per email.
    builder.Services.AddHttpClient<IEmailSender, PostmarkEmailSender>(client =>
        client.Timeout = TimeSpan.FromSeconds(15));

    Console.WriteLine("Email: sending through Postmark.");
}
else if (emailOptions.SmtpConfigured)
{
    builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();

    // Say plainly whether this reaches real people. Mail catchers run on the local machine;
    // anything else is a real server and a real inbox.
    var isLocalCatcher = emailOptions.Smtp.Host is "localhost" or "127.0.0.1" or "mailpit";

    Console.WriteLine(isLocalCatcher
        ? $"Email: sending to the local mail catcher at {emailOptions.Smtp.Host}:{emailOptions.Smtp.Port}. " +
          "Nothing leaves this machine - read it at http://localhost:8025"
        : $"Email: sending REAL mail via {emailOptions.Smtp.Host}:{emailOptions.Smtp.Port} " +
          $"as {emailOptions.FromAddress}. Messages will reach real inboxes.");
}
else
{
    // A fresh clone has no email account, so Development falls back rather than fails. Codes are
    // then read from the API console - the README says so, and this warning repeats it at run
    // time. Any other environment refuses to start before this sender is ever used.
    builder.Services.AddScoped<IEmailSender, ConsoleEmailSender>();

    Console.WriteLine(
        "WARNING  No email transport configured. Invitation codes and password-reset links " +
        "will be printed to this console instead of sent. Run 'docker compose up -d mailpit' " +
        "to receive them in a real inbox at http://localhost:8025.");
}

builder.Services.AddScoped<LoginHandler>();
builder.Services.AddScoped<GoogleSignInHandler>();
builder.Services.AddScoped<RefreshHandler>();
builder.Services.AddScoped<LogoutHandler>();
builder.Services.AddScoped<ForgotPasswordHandler>();
builder.Services.AddScoped<ResetPasswordHandler>();
builder.Services.AddScoped<ChangePasswordHandler>();
builder.Services.AddScoped<CurrentUserHandler>();
builder.Services.AddScoped<UpdateTimeZoneHandler>();
builder.Services.AddScoped<AdminProfileHandler>();
builder.Services.AddScoped<CreateInvitationHandler>();
builder.Services.AddScoped<ValidateInvitationHandler>();
builder.Services.AddScoped<ManageInvitationsHandler>();
builder.Services.AddScoped<InviteParentHandler>();
builder.Services.AddScoped<RegisterHandler>();
builder.Services.AddSingleton<IRegistrationTokenService, RegistrationTokenService>();

// --- athletes module -----------------------------------------------------
builder.Services.AddScoped<IAthletesDbContext>(sp => sp.GetRequiredService<AppDbContext>());
builder.Services.AddScoped<CreateProfileHandler>();
builder.Services.AddScoped<CompleteProfileHandler>();
builder.Services.AddScoped<SportCatalogueHandler>();
builder.Services.AddScoped<SetAccountStatusHandler>();
builder.Services.AddScoped<AthleteDirectory>();
builder.Services.AddScoped<SessionChangeCounters>();

// --- packages module ---------------------------------------------------
builder.Services.AddScoped<IPackagesDbContext>(sp => sp.GetRequiredService<AppDbContext>());
builder.Services.AddScoped<PackageOptionHandler>();
builder.Services.AddScoped<CustomPriceHandler>();
builder.Services.AddScoped<SetLoyaltyHandler>();

// Spans Packages and Athletes, so it lives in the composition root and reads only.
builder.Services.AddScoped<CatalogueReader>();
builder.Services.AddScoped<PackagePurchaseService>();

// The feature lines a purchased package was sold with. Spans Packages and Finance, which
// may not reference each other, so the join lives here and reads only.
builder.Services.AddScoped<PurchasedPackageFeatureReader>();

// What a purchased package was spent on. Spans Packages, Scheduling and Athletes, so it lives
// here for the same reason CatalogueReader does, and reads only.
builder.Services.AddScoped<PackageSessionHistoryReader>();

// Purchase and payment - Phase 8. Writes to Finance and Packages at once, so it lives in the
// Api project for the same reason attendance does.
builder.Services.Configure<InstaPayOptions>(
    builder.Configuration.GetSection(InstaPayOptions.SectionName));
builder.Services.AddScoped<IFinanceDbContext>(sp => sp.GetRequiredService<AppDbContext>());
builder.Services.AddScoped<PurchaseReader>();
builder.Services.AddScoped<PurchaseCheckoutService>();

// Expenses need nothing from another module - no athlete, no package, no relationship to
// declare - so unlike the two above, the handler lives inside Finance itself.
builder.Services.AddScoped<ExpenseHandler>();

// Money in and money out together. Spans Finance and Identity (the Admin's time zone), so
// it lives here like AdminDashboardReader, and reads only.
builder.Services.AddScoped<FinanceSummaryReader>();

// Admin Home - Phase 9. Reads across Scheduling, Athletes and Identity, so it is a read model
// in the composition root like AthleteDirectory and CatalogueReader.
builder.Services.AddScoped<AdminDashboardReader>();
builder.Services.AddScoped<MonthlyReportReader>();
builder.Services.AddScoped<DailyQuotes>();
builder.Services.AddScoped<MonthlyReportJob>();
builder.Services.AddSingleton<MonthlyReportLinks>();

// Attendance - Phase 6. Writes to Scheduling and Packages at once, so it lives in the Api
// project rather than in either module (CLAUDE.md section 4).
builder.Services.Configure<FeatureOptions>(builder.Configuration.GetSection(FeatureOptions.SectionName));
builder.Services.AddScoped<AttendanceService>();

// --- scheduling / Calendly ----------------------------------------------
builder.Services.AddOptions<CalendlyOptions>()
    .Bind(builder.Configuration.GetSection(CalendlyOptions.SectionName));
builder.Services.AddScoped<ISchedulingDbContext>(sp => sp.GetRequiredService<AppDbContext>());
builder.Services.AddScoped<BookingLinkCatalogue>();
builder.Services.AddScoped<SchedulingService>();
builder.Services.AddScoped<ObservationRequestService>();
builder.Services.AddScoped<ObservationRequestReader>();
builder.Services.AddScoped<ObservationEligibility>();
builder.Services.AddScoped<SessionNoteHistoryReader>();
builder.Services.AddSingleton<SessionCalendar>();

// --- session note images / object storage ------------------------------
// Private S3. The bucket and region are supplied by each deployment (Storage__S3__BucketName,
// Storage__S3__Region) and ship empty, like Payments__InstaPay__*. Credentials are NEVER
// configured - the AWS SDK's default chain supplies the ECS task role in production. Nothing
// here contacts AWS at startup: with no bucket, or no credentials, the API still boots and only
// the attachment endpoints answer 503 STORAGE_UNAVAILABLE. A half-configured bucket (a name but
// no region) is a deployment mistake, and fails at startup rather than on the first upload.
builder.Services.AddOptions<StorageOptions>()
    .Bind(builder.Configuration.GetSection(StorageOptions.SectionName))
    .Validate(o => o.UploadUrlMinutes is >= 1 and <= 60, "Storage:UploadUrlMinutes must be 1-60.")
    .Validate(o => o.DownloadUrlMinutes is >= 1 and <= 60, "Storage:DownloadUrlMinutes must be 1-60.")
    .Validate(o => o.MaxImageBytes > 0, "Storage:MaxImageBytes must be positive.")
    .Validate(o => o.MaxAttachmentsPerNote > 0, "Storage:MaxAttachmentsPerNote must be positive.")
    .Validate(o => !o.IsConfigured
                   || !string.IsNullOrWhiteSpace(o.S3.Region)
                   || !string.IsNullOrWhiteSpace(o.S3.ServiceUrl),
        "Storage:S3:Region must be set when Storage:S3:BucketName is (Storage__S3__Region).")
    .Validate(o => string.IsNullOrWhiteSpace(o.S3.ServiceUrl)
                   || (Uri.TryCreate(o.S3.ServiceUrl, UriKind.Absolute, out var u)
                       && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)),
        "Storage:S3:ServiceUrl must be an absolute http(s) URL, or empty for AWS.")
    .ValidateOnStart();

// Say at startup which storage this process will use, as the email transport does. Read here
// for the message only; the running code resolves the options per request.
var storageOptions = builder.Configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new();
Console.WriteLine(storageOptions.IsConfigured
    ? $"Storage: session note images in S3 bucket {storageOptions.S3.BucketName} " +
      $"({(string.IsNullOrWhiteSpace(storageOptions.S3.ServiceUrl) ? storageOptions.S3.Region : storageOptions.S3.ServiceUrl)}), " +
      "credentials from the AWS default chain."
    : "WARNING  No object storage configured (Storage__S3__BucketName). Session note image " +
      "endpoints will answer 503 STORAGE_UNAVAILABLE; everything else works.");
builder.Services.AddSingleton<IObjectStorage, S3ObjectStorage>();
builder.Services.AddScoped<SessionNoteAttachmentService>();
builder.Services.AddScoped<SessionNoteAttachmentCleanupJob>();
builder.Services.AddSingleton<ICalendlyWebhookVerifier, CalendlyWebhookVerifier>();
builder.Services.AddSingleton<ICalendlyWebhookParser, CalendlyWebhookParser>();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<ICalendlyClient, CalendlyClient>((sp, client) =>
{
    var configured = sp.GetRequiredService<IOptions<CalendlyOptions>>().Value;
    client.BaseAddress = new Uri(configured.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(15);
});
var jobsEnabled = builder.Configuration.GetValue("Jobs:Enabled", true);
if (jobsEnabled)
{
    builder.Services.AddHangfire(configuration => configuration
        .UseSimpleAssemblyNameTypeSerializer()
        .UseRecommendedSerializerSettings()
        .UsePostgreSqlStorage(options => options.UseNpgsqlConnection(
            builder.Configuration.GetConnectionString("Postgres"))));
    builder.Services.AddHangfireServer(options => options.Queues = ["default", "calendly"]);
    builder.Services.AddSingleton<ISchedulingJobScheduler, HangfireSchedulingJobScheduler>();
}
else builder.Services.AddSingleton<ISchedulingJobScheduler, DisabledSchedulingJobScheduler>();
builder.Services.AddScoped<CalendlySynchronizationJobs>();

// --- notifications -------------------------------------------------------
// Persisted first, delivered second (architecture 10.1). Web Push needs a VAPID key pair; without
// one the API runs normally, notifications reach the in-app Centre, and push is skipped. Half a
// pair is a deployment mistake and fails here rather than on the first push.
builder.Services.AddOptions<PushOptions>()
    .Bind(builder.Configuration.GetSection(PushOptions.SectionName))
    .Validate(o => o.IsConfigured || (string.IsNullOrWhiteSpace(o.Vapid.PublicKey)
                                      && string.IsNullOrWhiteSpace(o.Vapid.PrivateKey)),
        "Push:Vapid needs PublicKey, PrivateKey and Subject together (Push__Vapid__PublicKey, " +
        "Push__Vapid__PrivateKey, Push__Vapid__Subject). Generate a pair with: dotnet run -- vapid-keys")
    .Validate(o => !o.IsConfigured || o.Vapid.Subject.StartsWith("mailto:", StringComparison.Ordinal)
                   || o.Vapid.Subject.StartsWith("https://", StringComparison.Ordinal),
        "Push:Vapid:Subject must be a mailto: or https: address. Apple refuses pushes without one.")
    .ValidateOnStart();
var pushOptions = builder.Configuration.GetSection(PushOptions.SectionName).Get<PushOptions>() ?? new();
Console.WriteLine(pushOptions.IsConfigured
    ? "Push: Web Push with VAPID is configured."
    : "WARNING  No VAPID keys (Push__Vapid__*). Notifications reach the in-app Centre and email; " +
      "push is skipped. Generate keys with: dotnet run -- vapid-keys");
builder.Services.AddHttpClient<IWebPushSender, VapidWebPushSender>(client => client.Timeout = TimeSpan.FromSeconds(15));

builder.Services.AddScoped<INotificationsDbContext>(sp => sp.GetRequiredService<AppDbContext>());
builder.Services.AddScoped<NotificationInbox>();
builder.Services.AddScoped<NotificationAudience>();
builder.Services.AddScoped<ActivityNotifications>();
builder.Services.AddScoped<NotificationPublisher>();
builder.Services.AddScoped<NotificationDeliveryJob>();
builder.Services.AddScoped<SchedulingChangeNotificationJob>();
builder.Services.AddScoped<SessionReminderJob>();
builder.Services.AddScoped<AthleteBroadcasts>();
builder.Services.AddScoped<WeeklyBookingReminderJob>();
builder.Services.AddScoped<PointsAccess>();
builder.Services.AddScoped<BeyondMovement.Api.Letters.LetterSettings>();
builder.Services.AddScoped<BeyondMovement.Api.Reports.ReportExclusions>();
builder.Services.AddScoped<PointsService>();
builder.Services.AddScoped<PointsNotifications>();
builder.Services.AddScoped<DailyTodayNotificationJob>();
builder.Services.AddScoped<MonthlyRepliesBonusJob>();
// Resolved per scope, not chosen here: configuration read during registration is invisible to the
// test host (CLAUDE.md 7.4). With Hangfire running, delivery is a retried background job; without
// it, delivery happens inline, once.
builder.Services.AddScoped<INotificationDispatcher>(sp =>
    sp.GetRequiredService<IConfiguration>().GetValue("Jobs:Enabled", true)
    && sp.GetService<IBackgroundJobClient>() is { } backgroundJobs
        ? new HangfireNotificationDispatcher(backgroundJobs)
        : ActivatorUtilities.CreateInstance<InlineNotificationDispatcher>(sp));

// --- chat ----------------------------------------------------------------
builder.Services.Configure<ChatOptions>(builder.Configuration.GetSection(ChatOptions.SectionName));
builder.Services.AddScoped<IChatDbContext>(sp => sp.GetRequiredService<AppDbContext>());
builder.Services.AddScoped<ChatService>();
builder.Services.AddScoped<ChatAttachmentCleanupJob>();
builder.Services.AddScoped<ICalendlyReconciler>(sp => sp.GetRequiredService<CalendlySynchronizationJobs>());

builder.Services.AddValidatorsFromAssemblyContaining<LoginValidator>();
builder.Services.AddValidatorsFromAssemblyContaining<SavePackageOptionValidator>();
builder.Services.AddValidatorsFromAssemblyContaining<BookSessionValidator>();
builder.Services.AddValidatorsFromAssemblyContaining<CreatePurchaseValidator>();
builder.Services.AddValidatorsFromAssemblyContaining<SaveQuoteRequestValidator>();

builder.Services.AddApiRateLimiting();

// The PWA (Flutter Web). Origins come from Cors:AllowedOrigins per environment; native apps
// send no Origin header and are unaffected.
builder.Services.AddWebClientCors();

// Native apps keep the refresh token in JSON; the PWA opts into an HttpOnly cookie with
// X-Token-Transport: cookie from a trusted origin. Same handlers, same tokens, either way.
builder.Services.AddSingleton<TokenTransport>();

// Singleton: the counter has to outlive the request, or every attempt would be the first one.
builder.Services.AddSingleton<PasswordResetRateLimiter>();

// --- authentication ------------------------------------------------------
// Bearer options are built from JwtOptions by ConfigureJwtBearerOptions, so signing and
// validation cannot drift onto different keys.
builder.Services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearerOptions>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", p => p.RequireRole(nameof(UserRole.Admin)));
    options.AddPolicy("AthleteOnly", p => p.RequireRole(nameof(UserRole.Athlete)));
    options.AddPolicy("ParentOnly", p => p.RequireRole(nameof(UserRole.Parent)));

    // Deny by default — an endpoint must opt out with .AllowAnonymous().
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer<BearerSecurityTransformer>();
    options.AddSchemaTransformer<SchemaNormalizingTransformer>();
});

builder.Services.AddHealthChecks()
    .AddDbContextCheck<AppDbContext>();

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<StorageExceptionHandler>();
builder.Services.AddExceptionHandler<JsonExceptionHandler>();

var app = builder.Build();

// One-off deploy commands (`migrate`, `seed-admin`) run from this same image, do their job and
// exit. They run before anything below can touch the database or start the web server.
if (OperatorCommands.Find(args) is { } operatorCommand)
{
    Environment.ExitCode = await OperatorCommands.RunAsync(operatorCommand, app.Services);
    return;
}

var recurringJobs = app.Services.GetService<IRecurringJobManager>();
if (app.Configuration.GetValue("Jobs:Enabled", true) && recurringJobs is not null)
{
    // Only with a Calendly token. Without one every run would fail, log an error and retry, around
    // the clock. Hangfire keeps recurring jobs in the database, so an earlier registration is
    // removed explicitly rather than merely not re-added.
    if (app.Services.GetRequiredService<IOptions<CalendlyOptions>>().Value.Configured)
    {
        recurringJobs.AddOrUpdate<CalendlySynchronizationJobs>(
            CalendlySynchronizationJobs.ReconciliationJobId,
            job => job.ReconcileAsync(CancellationToken.None),
            $"*/{Math.Clamp(builder.Configuration.GetValue("Calendly:ReconciliationMinutes", 15), 5, 60)} * * * *");
    }
    else
    {
        recurringJobs.RemoveIfExists(CalendlySynchronizationJobs.ReconciliationJobId);
        app.Logger.LogWarning(
            "Calendly is not configured (Calendly__ApiToken is empty): booking sync is off and " +
            "booking endpoints answer CALENDLY_UNAVAILABLE.");
    }

    // Abandoned uploads and deleted notes' images: objects first, rows second, every 30 minutes.
    recurringJobs.AddOrUpdate<SessionNoteAttachmentCleanupJob>(
        SessionNoteAttachmentCleanupJob.RecurringJobId,
        job => job.RunAsync(CancellationToken.None),
        "*/30 * * * *");

    // Bookings, reschedules and cancellations become notifications within a minute of landing in
    // the scheduling outbox; reminders go a day and an hour ahead; unsent chat uploads are removed.
    recurringJobs.AddOrUpdate<SchedulingChangeNotificationJob>(
        SchedulingChangeNotificationJob.RecurringJobId,
        job => job.RunAsync(CancellationToken.None),
        "* * * * *");
    recurringJobs.AddOrUpdate<SessionReminderJob>(
        SessionReminderJob.RecurringJobId,
        job => job.RunAsync(CancellationToken.None),
        "*/15 * * * *");
    // Saturday morning: athletes with nothing booked for the week starting Sunday are reminded.
    recurringJobs.AddOrUpdate<WeeklyBookingReminderJob>(
        WeeklyBookingReminderJob.RecurringJobId,
        job => job.RunAsync(CancellationToken.None),
        WeeklyBookingReminderJob.Cron,
        new RecurringJobOptions { TimeZone = DashboardPeriods.Resolve(WeeklyBookingReminderJob.ScheduleTimeZone) });
    // The coach's report for the month that just ended, emailed on the 1st.
    recurringJobs.AddOrUpdate<MonthlyReportJob>(
        MonthlyReportJob.RecurringJobId,
        job => job.RunAsync(CancellationToken.None),
        MonthlyReportJob.Cron,
        new RecurringJobOptions { TimeZone = DashboardPeriods.Resolve(MonthlyReportJob.ScheduleTimeZone) });
    // 9:00 every morning: athletes are called to reply to Beyond Movement Today.
    recurringJobs.AddOrUpdate<DailyTodayNotificationJob>(
        DailyTodayNotificationJob.RecurringJobId,
        job => job.RunAsync(CancellationToken.None),
        DailyTodayNotificationJob.Cron,
        new RecurringJobOptions { TimeZone = DashboardPeriods.Resolve(DailyTodayNotificationJob.ScheduleTimeZone) });
    // Just after midnight on the 1st: the monthly reply bonus for the month that ended.
    recurringJobs.AddOrUpdate<MonthlyRepliesBonusJob>(
        MonthlyRepliesBonusJob.RecurringJobId,
        job => job.RunAsync(CancellationToken.None),
        MonthlyRepliesBonusJob.Cron,
        new RecurringJobOptions { TimeZone = DashboardPeriods.Resolve(MonthlyRepliesBonusJob.ScheduleTimeZone) });
    recurringJobs.AddOrUpdate<ChatAttachmentCleanupJob>(
        ChatAttachmentCleanupJob.RecurringJobId,
        job => job.RunAsync(CancellationToken.None),
        "*/30 * * * *");
}

// --- pipeline ------------------------------------------------------------
// First, so request logging, the rate limiter and everything after see the caller's real
// address rather than API Gateway's. See ClientAddress for what is trusted and why.
app.UseForwardedHeaders();

app.UseSerilogRequestLogging();
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    // .NET 10 generates the OpenAPI document itself; it is served at /openapi/v1.json.
    // That file IS the contract handed to the Flutter developer (contract/openapi.yaml).
    // Anonymous, or the deny-by-default fallback policy locks the contract behind a token
    // you cannot get without reading the contract. Development only either way.
    app.MapOpenApi().AllowAnonymous();
    app.MapScalarApiReference().AllowAnonymous();   // local UI at /scalar/v1
}

// Before the rate limiter and authentication: a preflight carries no token and must be answered
// here, never refused with 401 or counted against a limit. After the exception handler, which
// clears headers when it rewrites a failure - CORS adds its headers as the response starts, so a
// 500 still reaches the PWA readable rather than as an opaque network error.
app.UseCors(WebClientCors.PolicyName);

// Serves wwwroot, which holds the brand assets referenced by emails. A mail client fetches
// the logo over the public internet when the message is opened, so the file needs a real URL —
// committing it to the repository alone is not enough.
app.UseStaticFiles();

app.UseRateLimiter();

app.UseAuthentication();

// Between the two: a parent's request is refused unless the endpoint lets parents in, or carried
// on as their child, before the endpoint's own policy is checked.
app.UseMiddleware<ParentAccessMiddleware>();

app.UseAuthorization();

// After authorization, so it only ever runs for a request that got that far.
app.UseMiddleware<PausedAccountMiddleware>();

app.MapHealthChecks("/health").AllowAnonymous();

app.MapGet("/api/v1/ping", () => Results.Ok(new { message = "pong" })).AllowAnonymous();

app.MapAuthEndpoints();
app.MapInvitationEndpoints();
app.MapRegistrationEndpoints();
app.MapAthleteProfileEndpoints();
app.MapSportEndpoints();
app.MapQuoteEndpoints();
app.MapPointsEndpoints();
app.MapLetterEndpoints();
app.MapAnnouncementEndpoints();
app.MapParentEndpoints();
app.MapFollowUpEndpoints();
app.MapReportEndpoints();
app.MapAthleteEndpoints();
app.MapPackageOptionEndpoints();
app.MapPricingEndpoints();
app.MapPreferenceEndpoints();
app.MapSchedulingEndpoints();
app.MapBookingLinkEndpoints();
app.MapPurchasedPackageEndpoints();
app.MapPurchaseEndpoints();
app.MapFinanceEndpoints();
app.MapAttendanceEndpoints();
app.MapObservationRequestEndpoints();
app.MapSessionNoteEndpoints();
app.MapSessionNoteAttachmentEndpoints();
app.MapDashboardEndpoints();
app.MapNotificationEndpoints();
app.MapChatEndpoints();

if (app.Environment.IsDevelopment())
{
    // Development only. Staging and production apply migrations as a deliberate deploy
    // step, never on startup — an app that migrates itself can rewrite a database
    // nobody meant to touch.
    using (var scope = app.Services.CreateScope())
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();

    await app.Services.SeedAdminAsync();
}

app.Run();

public partial class Program;   // lets integration tests start the app
