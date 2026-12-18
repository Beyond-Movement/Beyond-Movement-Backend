# CLAUDE.md: Beyond Movement Backend

The starting point for any Claude session in this repository. It covers:
- what the product is,
- how the system is built and released,
- how production is run,
- the rules and traps already paid for.

Read it fully before changing anything. Last updated 2026-12-17.

> `skills/CLAUDE (1).md` is the original phase-by-phase guide. It still holds useful detail on:
> - invariants,
> - pricing,
> - email,
> - .NET traps.
>
> Its "where we are" and "open decisions" sections are out of date. Where it disagrees with this file, **this file wins**.

---

## 1. The product, in one minute

**Beyond Movement** is a mental-coaching app for **one coach** and her athletes.
- The coach is called **Nanno** in conversation. In the app she is the **Admin**.
- It is **live in production since 2026-12-06**, and real athletes and parents use it every day.

| Role | Who | What they do |
|---|---|---|
| **Admin** | Nanno, the only one | <ul><li>Invites athletes and parents.</li><li>Sells packages and confirms payments.</li><li>Runs sessions, writes session notes, chats.</li><li>Sees the dashboard, finance and monthly report.</li></ul> |
| **Athlete** | Invited only | <ul><li>Books online or face-to-face sessions through Calendly, inside the app.</li><li>Requests packages and pays by InstaPay.</li><li>Reads their session notes.</li><li>Chats with Nanno.</li><li>Requests observations.</li></ul> |
| **Parent** | Invited by Nanno from an athlete's profile | Acts **for one selected child** (sent as header `X-Athlete-Id`). Can:<ul><li>book, reschedule and cancel sessions;</li><li>request observations;</li><li>choose and pay for packages;</li><li>request one **follow-up call** a month.</li></ul>Can never see session notes or tasks, use chat, or edit the profile. |

Who you are working with:
- **The repository owner, Ahmed,** asks for the changes and approves anything that touches production.
- **Nanno is the end user.** Write any explanation meant for her in plain, non-technical language.

### Domain vocabulary
- **Package.** Two are sold: **Basic** and **Beyond**, 4 sessions each in production.
  - A *package option* is the catalogue entry.
  - A *purchased package* is what an athlete owns. It has a balance of sessions, and only one may be active at a time.
- **Purchase**, also called a *package request*. An athlete picks a package and pays by InstaPay outside the app.
  - The purchase is `Pending` until Nanno taps *Mark as Paid*. Only then is the purchased package created.
  - Nanno can **cancel** a pending request. This is a soft delete: the status becomes `Cancelled` and the row is kept as history.
  - A `Paid` purchase can never be cancelled or returned to `Pending`.
- **Session.** `Online` or `FaceToFace`, booked through Calendly. Others:
  - **Observation:** Nanno watches a match or training.
  - **Follow-up call:** for parents. Free, 30 minutes, online, at most one per calendar month.
- **Attendance.** *Mark attended* or *no-show* takes exactly one session from the package.
- **Session note.** Nanno writes it after a session. It has a title, content and up to 5 images, and is **shared with the athlete**.
- **Sponsored athlete.** Has a Beyond package with no payment (free).
- **Imported history.** Packages and sessions from before the app, brought in from Nanno's sheet. They are history only and never count in Finance, the dashboard or reports. See §6.

---

## 2. Stack and shape

| Concern | Choice |
|---|---|
| Runtime | **.NET 10**, C# with nullable enabled, `TreatWarningsAsErrors` (a warning fails CI) |
| API | ASP.NET Core **Minimal APIs** under `/api/v1`, one endpoints file per area in `src/BeyondMovement.Api/Endpoints/` |
| Data | **PostgreSQL**: 16 in production (RDS), 18 locally (Docker). **EF Core 10** code-first migrations |
| Jobs | **Hangfire** on Postgres (`Jobs__Enabled` turns them off, which every one-off task does). The jobs:<ul><li>Calendly sync, every ~15 minutes;</li><li>scheduling-change notifications;</li><li>session reminders, 24 hours and 1 hour before;</li><li>weekly booking reminder, Saturday;</li><li>monthly report, on the 1st, emailed with an Excel file;</li><li>attachment cleanup.</li></ul> |
| Auth | Custom JWT plus rotating refresh tokens (web uses an httpOnly cookie with `X-Token-Transport: cookie`), Google sign-in for existing accounts only, invitation-only registration |
| Email | Amazon **SES SMTP** in production. Locally, Mailpit. The code comments mention Postmark; production does **not** use it |
| Files | Private **S3** with pre-signed two-phase upload: session-note images, chat voice and photos, the "Beyond Movement Today" sheet |
| Push | **Web Push (VAPID)**, because the client is a PWA. **No SignalR or WebSockets**: chat and notifications poll |
| Calendly | Source of truth for booked slots: webhooks plus reconciliation. Event types are configured per delivery type |
| Tests | xUnit plus **Testcontainers** (integration tests need Docker) |
| Docs | Built-in OpenAPI plus Scalar at `/scalar/v1` |

### Projects
```
src/
  BeyondMovement.Api/            host, endpoints, middleware, Hangfire jobs, cross-module services
    Operations/                  operator commands (migrate, import-history, lookup-accounts …)
  BeyondMovement.Infrastructure/ AppDbContext, Migrations/, Calendly, Email, Google, Push, Storage
  BeyondMovement.Modules.*       Identity, Athletes, Packages, Scheduling, Finance, Notifications, Chat
  BeyondMovement.SharedKernel/   Result, Error, IClock, PagedResult, Currency …
tests/ BeyondMovement.UnitTests, BeyondMovement.IntegrationTests
contract/ openapi.yaml + CHANGELOG.md   ← the ONLY link to the Flutter app
skills/   the original brief (spec, architecture, UX, roadmap). Read for intent; it lags the code
```

**Dependency rule:**
- Modules depend only on SharedKernel, never on each other or on Infrastructure.
- Anything spanning two modules lives in `Api/`. Examples: `PurchaseCheckoutService`, `AthleteDirectory`, `Api/Dashboard`, `Api/Notifications`, `Api/Parents`.

---

## 3. Golden rules (how Ahmed wants work done)

1. **Production has real users.** A change must leave existing athletes, parents and Nanno unaffected unless the change is the point.
   - The app's old version stays cached on phones until it is reopened. So responses must stay **backward compatible**: add fields, never rename or remove them.
   - Never return an enum value the current app cannot parse to a screen that doesn't ask for it.
2. **Confirm before anything outward-facing:** deploying, changing production data, or deleting AWS resources. "Deploy" from Ahmed means run the full release flow (§5).
3. **Production data changes:**
   - Always do a dry run first.
   - Then take an RDS snapshot (§6).
   - Then the real run.
4. **Git:**
   - Branch from `development`. Never commit to `main` or `development` directly.
   - Stage **explicit paths**: never `git commit -a` or `git add .`. The repo root has untracked videos that must not be committed.
   - Add an attribution line if your setup requires one.
5. **Contract discipline.** Any change to a request or response:
   - update `contract/CHANGELOG.md` (newest at the top);
   - regenerate `contract/openapi.yaml`.

   The Flutter repo depends on them.
6. **Tests first for behaviour changes.** Add an integration test that fails without the fix. Full suite before a PR:
   - `dotnet build` must have zero warnings;
   - `dotnet test` must pass.
7. **Weeks run Sunday to Saturday,** in the coach's time zone **Africa/Cairo**. This applies to the dashboard, the finance "Weekly" figure, reminders and calendars. Never ISO or Monday weeks.
8. **Money is integer piastres** (`…Minor` fields; 100 = 1 EGP). Never decimals in the API.
9. **Never print secret values** (Calendly token, JWT key, SMTP password, VAPID private key, connection string). Read secret *names* only. The user's personal email is private: do not put it in commits, PRs or external requests.
10. Explain in plain language. Ahmed relays things to Nanno.
11. **This repo is public:** no infrastructure names, emails or personal data in code, docs, commits or PRs (see §6).

---

## 4. Running locally

```bash
docker compose up -d                       # postgres (host port 5433), pgadmin :5050, mailpit :8025
dotnet user-secrets set "Jwt:SigningKey" "<64 random chars>" --project src/BeyondMovement.Api
dotnet user-secrets set "Seed:AdminPassword" "<pick>"        --project src/BeyondMovement.Api
dotnet run --project src/BeyondMovement.Api                   # http://localhost:5229, migrates + seeds in Development
dotnet build && dotnet test                                   # tests need Docker running
dotnet ef migrations add <Name> -p src/BeyondMovement.Infrastructure -s src/BeyondMovement.Api
```
- Local database: `mentalcoaching`, user `mc`, port 5433.
- Run with `Jobs__Enabled=false` if you don't want Hangfire running locally.
- Calendly is unconfigured locally. Booking endpoints then answer `CALENDLY_UNAVAILABLE`; that is expected.
- Docker Desktop stops often on this Mac. A `DockerUnavailableException` in tests is the environment, not the code.
- **Regenerating the contract:** run the API, then fetch `/openapi/v1.json` and convert it to YAML into `contract/openapi.yaml`.
- Full setup notes are in `README.md`.

---

## 5. Release flow (backend)

```
feature branch ──PR──► development ──release PR──► main ──► "Deploy Production" (GitHub Actions)
```
- `backend-ci` runs build and tests on every PR. Wait for it to pass before merging. `gh pr checks <n>`.
- Release PR: `gh pr create --base main --head development --title "Release: …"`. Merge it with a **merge commit** (not a squash).
- **Deploy Production** (`.github/workflows/deploy-production.yml`):
  1. build and test;
  2. build an arm64 image and push it to the container registry;
  3. register a new task definition revision from the current one, changing only the image;
  4. run `migrate` as a one-off ECS task, which stops the deploy if it fails;
  5. update the ECS service and wait until it is stable.
- **Verify** after a deploy:
  - `curl https://api.beyondmovementbyn.com/health` returns `Healthy`;
  - a new route answers `401` without a token;
  - `gh run list --workflow "Deploy Production" -L 1`.
- Environment variables and secrets live **in the task definition**, and the deploy copies them forward. To add a setting, register a new revision by hand (copy the current one, add the variable) and update the service. Never put production values in `appsettings.json`.
- A Flutter release is separate (see the mobile repo's CLAUDE.md). Release the backend first when the app depends on a new endpoint.

### A test that fails only in CI
It has happened. Example: Postgres keeps timestamps to the microsecond, while .NET keeps them to 100 ns. Fix it in a small `fix/…` PR into `development`. The open release PR picks it up automatically.

---

## 6. Production and data changes: see the private operations doc

**This repository is public.** Infrastructure names, account details, the operator scripts and the
data-import process are therefore kept in the **private** app repository, in
`../Beyond-Movement-Mobile/docs/operations.md` (with scripts in its `ops/`). Read that file before:
- touching production;
- running an operator command (`lookup-accounts`, `import-history`, `set-opening-balance` …);
- taking or deleting a database snapshot;
- importing an athlete's pre-app history.

**Never add account ids, resource names, emails or secret names to this repo, its PRs or its
commit messages.**

What is safe to know here:
- Production is AWS. The API runs on ECS Fargate behind an API Gateway HTTP API, with a **30 s
  timeout and no WebSockets**. The database is RDS Postgres 16. Files are in private S3. The PWA
  is served by S3 and CloudFront.
- **One small task** runs the API and the Hangfire jobs together.
- Operator commands (`src/BeyondMovement.Api/Operations/`) run as one-off tasks from the same
  image. **The deploy's `migrate` step is the only way the schema changes.** The API never
  migrates on startup.
- **Before any production data change:**
  1. Dry run.
  2. Take one new manual database snapshot, then delete the previous one (the owner keeps
     exactly one).
  3. The real run.
- **Imported history** (athletes' records from before the app) is history only. Imported rows
  never count in Finance, the dashboard or reports, and the import skips any athlete who already
  has a package.
- **Never regenerate the VAPID keys.** That breaks every device's push subscription. Never run
  `reset-test-data`.

## 7. Feature map (what exists; details in `contract/CHANGELOG.md`)
- **Auth and onboarding:**
  - Invitations use a 10-character code. Registration has no name; the name comes from Complete Profile (sport from `GET /sports`, phone in E.164).
  - Password reset, Google sign-in.
  - A paused athlete keeps the app; only booking is closed.
- **Packages:**
  - Catalogue with features, archive and restore.
  - Loyalty gives 15% off, rounded to 0.1 EGP. Per-athlete custom prices.
  - The pricing rule exists only in `PackagePricing`.
- **Purchases and finance:**
  - Status is `Pending | Paid | Cancelled`. InstaPay details come from configuration.
  - Finance: income, expenses, summary by Weekly/Monthly/Yearly/All Time; the opening balance counts in All Time only.
  - Monthly report: Excel, emailed on the 1st, exportable any time.
- **Scheduling:**
  - Calendly booking for the athlete; Nanno can also book for an athlete. Reschedule or cancel up to 24 hours before.
  - Nanno adds sessions herself. Observations need a week's notice. Meeting links are fetched from Calendly. New Cairo bookings count as face-to-face.
- **Attendance:** exactly-once deduction (row versions plus check constraints). Session notes with images.
- **Dashboard:** Admin home stats, attended sessions only.
- **Notifications:** notification centre, Web Push, and email for 5 important types. Reminders: 24 hours, 1 hour, and Saturday's weekly booking reminder.
- **Chat:** coach ↔ athlete text, voice and photos, delivered by polling plus push.
- **Content:**
  - Coach quotes (shown at random).
  - Announcements.
  - "Beyond Movement Today" (one for everyone, uploaded from a sheet; riddle answers are visible to the coach only).
- **Parents:**
  - `ParentAccessMiddleware` **denies by default**. Endpoints opt in with `.ParentActsForAthlete()` or `.ParentAllowed()`.
  - `X-Athlete-Id` must stay in the CORS allowed headers (`WebClientCors.Headers`).
  - Several older endpoints treat "not Athlete" as "coach", so a new role must never reach them ungated.
- **Not built:** To-dos (Phase 7, deferred), native store apps (the client is a PWA only).

---

## 8. Traps already paid for
- **Configuration read at startup is invisible to `WebApplicationFactory` tests.** Resolve options per request.
- `MapInboundClaims = false` is required everywhere a JWT is read.
- A computed collection property next to a mapped field becomes a second foreign key in EF. Use `Ignore` on it.
- **Replacing a child collection** inserts the new rows before deleting the old ones, which breaks unique indexes. Update the rows in place instead.
- A shared nullable enum schema makes `null` legal everywhere. `SchemaNormalizingTransformer` handles it.
- **Postgres timestamps are microseconds.** Compare round-tripped times within 1 ms in tests.
- **API Gateway allows 30 s at most.** Calendly calls must stay well within that; ask Calendly once per booking.
- **Adding an enum value** (as `Cancelled` was) breaks the cached old app if an unfiltered list returns it. Filter it from the default views, and add it as an explicit filter.
- **Check constraints encode status consistency**, e.g. `CK_PackagePurchases_PaidConsistency`. A new status needs the constraint updated in its migration.
- **Purchases use row locks** (`FOR UPDATE`) for mark-paid and cancel, so two taps cannot race.
- Email templates: every message has an HTML body and a plain-text body, in `EmailTemplates.cs`. Change both.

---

## 9. Related repository
- **The Flutter app (PWA)** is at `../Beyond-Movement-Mobile`. A second worktree, `../Beyond-Movement-Mobile-chat`, is often used for app work. It has its own `CLAUDE.md`.
- The app reads this repo's `contract/` (its own `contracts/` copy is old). When a feature spans both:
  1. build the backend;
  2. update the contract;
  3. build the app;
  4. release the backend, then the app.
