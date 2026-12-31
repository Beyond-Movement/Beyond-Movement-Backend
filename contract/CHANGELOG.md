# API contract changelog

Every change to a request or response shape is a breaking change for the Flutter app.
Record it here, regenerate `openapi.yaml`, and tell the mobile developer.

To regenerate: run the API, fetch `GET /openapi/v1.json`, and convert it to YAML.

---

## 2026-12-31: A follow-up call is free everywhere

**Behaviour only.** No request or response shape changes.

- `GET /sessions/{id}/package-progress` for a scheduled `FollowUpCall` (or an observation set not
  to deduct) now has `sessionNumber: null`; it used to predict "used + 1".
- `POST /sessions/{id}/attend` with `NoShow` on a `FollowUpCall` consumes nothing even when
  `deductSession` is `true` (still required, and ignored for these).
- The Admin dashboard statistics no longer count attended follow-up calls in
  `attendedSessions` / `totalMinutes`, so the total equals online + face-to-face + observation.

## 2026-12-25: The coach's Booking links

**Additive.** Two new endpoints; nothing existing changes shape.

- `GET /scheduling/links` (`AdminOnly`) → `BookingLinkResponse[]`, every Calendly link active in
  her Calendly, read fresh on each call: `id` (the Calendly event type id, as `/session-types`
  uses), `name`, `durationMinutes`, `schedulingUrl`, `locations` (`BookableLocation[]`),
  `deliveryType` (`Online | FaceToFace` only), `showInApp`, `isNew`. A link she has not set up
  yet has `isNew: true`, `showInApp: false`, and `deliveryType` guessed from its locations (an
  address means `FaceToFace`).
- `PUT /scheduling/links/{id}` (`AdminOnly`) with `UpdateBookingLinkRequest { showInApp,
  deliveryType }` (both required) → the link as listed. 400 `DELIVERY_TYPE_INVALID` unless
  `deliveryType` is `Online` or `FaceToFace` and `showInApp` is given; 404 `EVENT_TYPE_INVALID`
  for a link Calendly does not have; 503 `CALENDLY_UNAVAILABLE`.

Behaviour:
- `GET /scheduling/session-types` now lists the links she has switched on, plus the links in the
  server's configuration she has not touched (so nothing changes until she uses the screen).
- A hidden link is gone from `/session-types` and its availability answers 404, but sessions
  already booked through it keep syncing and can still be moved.
- Turning a link on starts a Calendly sync in the background, so bookings already made through it
  become sessions.
- `POST /scheduling/refresh` (Sync) now also refreshes the links straight away, instead of within
  five minutes.

## 2026-12-23: The coach's list of letters

**Additive.** One new endpoint; nothing existing changes.

- `GET /letters` (`AdminOnly`) → `CoachLettersResponse { year, letters: CoachLetterListItem[] }`.
  One row per letter started this year, drafts included, **without the text**:
  `athleteUserId`, `athleteName` (nullable), `state` (`Draft | Sealed | Open | Closed`),
  `photoCount`, `sealedAtUtc`, `opensAtUtc`, `updatedAtUtc`. Sealed and open letters first, then
  drafts, each by name. Open one with `GET /athletes/{athleteUserId}/letter`.

The demo clock can also run in minutes (`Letters__DemoMinutes`, which wins over
`Letters__DemoHours`): `demo` is unchanged; work the pace out from `sealedAtUtc`/`opensAtUtc`.

## 2026-12-23: "Letter to my 2027 self"

**Additive.** New endpoints only; nothing existing changes. Off for everyone until the server
enables it (a pilot list of athletes, or everyone).

Athlete (`AthleteOnly`; parents are refused):
- `GET /me/letter` → `MyLetterResponse`, always 200. `enabled: false` means show nothing.
  - `state`: `NotStarted | Draft | Sealed | Open | Closed` (`Closed`: the writing window passed
    with nothing sealed; show nothing).
  - `body` and `photos` come back only for a `Draft` or once `Open`. While `Sealed` they are null/empty.
  - `filledMonths` (0-12) is the one number behind the logo fill, the month name, the dots and the
    counter; `monthsLeft` = 12 − it (0 all of December, when it is full but locked until the 31st).
  - `firstOpen`: true the first time an `Open` letter is fetched, until `POST /me/letter/opened`.
  - `demo`: the demo clock is on (a letter opens `Letters__DemoHours` after sealing, one "month"
    per hour for 12 hours).
- `PUT /me/letter` `{ body, photoKeys }`: saves the draft (creates it on first save). 409
  `LETTER_SEALED`, 409 `LETTER_WINDOW_CLOSED` (after 31 Mar of the year, Cairo), 422
  `LETTER_PHOTO_INVALID`, 404 `LETTER_NOT_AVAILABLE`. At most 5 photos, 20,000 characters.
- `POST /me/letter/photo-uploads` `{ contentType, sizeBytes }` → `{ key, uploadUrl, method,
  headers, expiresAtUtc, maxSizeBytes }`, like the shop item pictures.
- `POST /me/letter/seal`: seals the saved draft; repeating it is a no-op 200. 422 `LETTER_EMPTY`,
  404 `LETTER_NOT_FOUND`. It opens at 00:00 Cairo on 31 Dec (or after the demo hours).
- `POST /me/letter/opened`: records that the celebration played.
- `DELETE /me/letter`: demo only (404 otherwise), to try the journey again.

Coach (`AdminOnly`):
- `GET /athletes/{athleteId}/letter` → `CoachLetterResponse` with the full text and photos at
  any time, sealed or not. 404 `LETTER_NOT_FOUND` when the athlete has none.

New error codes: `LETTER_NOT_AVAILABLE`, `LETTER_NOT_FOUND`, `LETTER_SEALED`,
`LETTER_WINDOW_CLOSED`, `LETTER_EMPTY`, `LETTER_PHOTO_INVALID`.
## 2026-12-23: the session booked before paying can be marked attended

**Behaviour only; no shape changes.** An athlete may book one session before their package is
paid, and now the coach can mark that session too.

- `POST /sessions/{id}/attend` for a session that would deduct, from an athlete with **no
  active package**, now answers **200** instead of 409. The session is Attended (or a deducting
  NoShow), with `consumedSessionCount` 0 and `package` and `progress` null. It is owed.
- The athlete's next package takes it as its **first** session the moment the package is
  created (`POST /purchases/{id}/mark-paid` or `POST /athletes/{id}/packages`): the new
  package comes back with `usedSessions` 1, and the session then shows under it as session 1.
- Only one session can be owed at a time. Marking a second one before a package exists is
  still **409 `ACTIVE_PACKAGE_NOT_FOUND`**, matching the one-booking rule.
- The app should enable Mark as Attended on a session whose athlete has no package, and let
  the server answer the 409 for a second one.

---

## 2026-12-20: the coach can hear about Beyond Movement Today responses

**Additive.** A fourth notification switch, for the coach.

- `GET /notifications/preferences` gains `todayRepliesEnabled` (boolean). It is **on** to start
  with, including for existing users, until she turns it off.
- `PUT /notifications/preferences` accepts `todayRepliesEnabled` (optional, nullable). Left
  out, as older apps do, it keeps its current value. The other three stay required.
- While it is on, an athlete's **first** response of the day (`PUT /me/today/reply`) sends the
  coach a notification of the new type **`TodayReplyShared`**:
  - title "New Beyond Movement Today response";
  - body "{athlete} shared a response to today's Beyond Movement Today.";
  - link `/admin/profile/today-responses`, and `subjectId` is the reply's id.
- Edits to a response are not told again. It goes to the Centre and by push, never by email.
- The app should show the switch on the coach's Notification settings only. Older apps show
  the new type as a generic notification.

---

## 2026-12-19: tokens, not points, in user-facing text

Text only; no field or code changes (fields keep their `points` names). Points notifications are
titled "You earned N tokens"; the Above & Beyond rule says "Your coach can give you tokens…"; the
`POINTS_NOT_AVAILABLE` message reads "Tokens are not available yet."

---

## 2026-12-18: morning call says tokens

The 9:00 Beyond Movement Today notification's body is now "Come share your response and earn
your tokens." Text only.

---

## 2026-12-18: Guru description

The `MonthlyReplies` rule ("Beyond Movement Today Guru") has a description again: "Record 20
Beyond Movement Today responses a month." Text only.

---

## 2026-12-18: points names from the coach

Text only; no field changes. The rule titles in `GET /points/rules` and the entry titles in the
points history are now the coach's names:

| Reason | Title |
|---|---|
| `TodayReply` | Beyond Movement Today |
| `SessionAttended` | From Mind To Body - Weekly Dose |
| `MonthlyReplies` | Beyond Movement Today Guru (rule description stays empty) |
| `PackagesBonus` | From Mind To Body - Consistently! |
| `CoachAward` | Above & Beyond |

The package rule's description is now "Every 3 packages you finish (finish, not buy): your 3rd,
6th, 9th and so on."

---

## 2026-12-18: points rules from the coach's review; test accounts

**Package bonus, changed.** 1,500 points for every **3rd finished** package (3rd, 6th, 9th …): a
package counts when it ends, either used up or closed early. Counting starts with the package each
athlete had on 2026-12-18; packages that ended before then never count. Free, sponsored and
imported packages don't count. (It was "every 3rd paid package".) The rule's description is now
"Every 3 packages you finish: your 3rd, 6th, 9th and so on."

**Monthly bonus rule.** Its title is now "Reply to Beyond Movement Today for 20 days per month" and
its `description` is an empty string: show no description when it is empty.

**Every point is told.** A `PointsEarned` notification now also follows a reply to Beyond Movement
Today (20) and an attended session (50), as it already did for awards, the package bonus and the
monthly bonus. Parents get copies as before.

**No catch-up at launch.** Points count from launch; the `points-preview`, `points-backfill-dry-run`
and `points-backfill` operator commands are removed.

**`GET /today-replies`**: each reply gains `repliesThisMonth` (additive), the athlete's days replied
this month.

**Test accounts.** Athletes listed in the server setting `Reports__ExcludedAthleteEmails` are left
out of Finance (`GET /finance/summary`, and `GET /purchases` unless `athleteId` names them), the
dashboard's figures (`GET /dashboard/admin` statistics) and the monthly report. They use the app as
normal and still appear on the coach's schedule and their own profile.

## 2026-12-18: the athlete's reply streak

`GET /me/points` returns two new fields (additive):
- `currentStreak`: days in a row the athlete replied to Beyond Movement Today, up to today (or
  yesterday when today has no reply yet). 0 when there is no streak.
- `repliesThisMonth`: days replied this month, towards the 20-day monthly bonus.

A parent reading their child's points (`X-Athlete-Id`) gets the child's.

## Points, replies to "Beyond Movement Today", and the points shop

**Added.** Athletes earn points; the balance is the sum of their points history (nothing is ever
taken away). The rules, exactly as paid, come from `GET /api/v1/points/rules` (any signed-in
athlete or Admin): `{ rules: [{ key, title, points, description }] }`.

| What | Points |
|---|---|
| First reply to the day's Beyond Movement Today | 20 (once a day) |
| A session marked attended (not follow-up calls; not imported history) | 50 |
| Every 3rd paid package (3rd, 6th, 9th …), however it was paid: the coach's *Mark as Paid* or a package she records; free and sponsored packages and imported history don't count | 1,500 |
| Replies on at least 20 days of a month, paid on the 1st | 50 |
| The coach's award | what she chooses |

Points count from the app's launch: every session attended and every package paid in the app is
paid (once) by the operator command `points-backfill`, dated when it happened. Imported pre-app
history never counts.

**Trying points with a few athletes first.** While the server setting `Points__PilotEmails` lists
emails, only those athletes have points; everyone else is unaffected:
- `GET /me/points` returns `enabled` (new). When it is `false`, the app shows **no** points tile,
  points page or reply button. A parent reads their child's `enabled` the same way.
- `PUT /me/today/reply` is 403 `POINTS_NOT_AVAILABLE` (new code) for an athlete without points.
- `GET /athletes/{athleteId}/points` returns `enabled` (new), so the coach's Points card can hide.
- `GET /points/athletes` lists only athletes with points, and `POST /points/awards` treats any
  other athlete as unknown (404 `ATHLETE_NOT_FOUND`).
- Sessions, package bonuses, the 9:00 call and the monthly bonus reach only athletes with points.
- `points-backfill` refuses until the setting is removed. Removing it is the launch: `enabled`
  becomes `true` for everyone, with no app release.

**Parents** read their child's points with `X-Athlete-Id`: `GET /me/points`, `GET /me/points/history`
and `GET /points/rules`. They can't read or write the child's reply (`/me/today` is 403 `PARENT_NOT_ALLOWED`).

**Athlete:**
- `GET /me/today` → `{ date, text, author, reply: { id, text, createdAtUtc, updatedAtUtc } | null, replyPoints }`.
- `PUT /me/today/reply { text }` (required, max 1000) → `{ reply, pointsEarned, balance }`. It
  creates today's reply or edits it. Only today can be replied to (the coach's calendar).
  `pointsEarned` is 20 for the first reply and 0 for an edit. Only the coach reads replies.
- `GET /me/points` → `{ balance }`.
- `GET /me/points/history?page&pageSize` → a paged list of `{ id, points, reason, title, note, createdAtUtc }`,
  newest first. `reason` is one of `TodayReply`, `SessionAttended`, `PackagesBonus`,
  `MonthlyReplies` or `CoachAward`. For a coach award, `note` is her reason.

**Admin:**
- `GET /today-replies?page&pageSize` → paged by **day**, newest first:
  `{ date, text, replyCount, replies: [{ id, athleteUserId, athleteName, text, createdAtUtc, updatedAtUtc, currentStreak }] }`.
  Today is always the first entry of page 1, even with no replies yet.
- `GET /points/athletes` → each athlete's `{ athleteUserId, name, balance, currentStreak, repliesThisMonth, lastReplyOn }`.
  `currentStreak` counts the days in a row up to today, or up to yesterday when there is no reply
  today yet.
- `GET /athletes/{athleteId}/points` → `{ balance, currentStreak, repliesThisMonth, lastReplyOn }`.
- `GET /athletes/{athleteId}/points/history` → paged, the same as the athlete's history.
- `POST /points/awards { athleteUserIds, points (1–100000), reason (required, max 300) }` →
  `{ awarded, points, athleteUserIds }`. If any id is not one of her athletes, the answer is
  `404 ATHLETE_NOT_FOUND` and nothing is awarded.
- **The shop.** Only the coach sees it for now; athletes can't spend points yet.
  - `GET /shop-items` returns the items cheapest first: `{ id, name, description, points, imageKey, imageUrl, createdAtUtc, updatedAtUtc }`.
  - `POST /shop-items` creates an item, `PUT /shop-items/{id}` replaces it, and
    `DELETE /shop-items/{id}` removes it. The body is `{ name, description?, points, imageKey? }`.
    An unknown item answers `404 SHOP_ITEM_NOT_FOUND`.
  - **Adding a picture:**
    1. `POST /shop-items/image-uploads { contentType, sizeBytes }` →
       `{ imageKey, uploadUrl, method, headers, expiresAtUtc, maxSizeBytes }`.
    2. PUT the bytes to `uploadUrl`.
    3. Save the item with that `imageKey`.

    When the item is saved, the picture is checked: it must exist and have the right size, type
    and file signature. If not, the answer is `422 SHOP_IMAGE_INVALID`. On an edit, send
    `imageKey` unchanged to keep the picture, or null to remove it.

**Added notification types.** Older apps show them as a generic notification.
- `BeyondMovementToday`: sent at 9:00 Cairo time to every active athlete. The title is "Good Morning, this is your
  calling from Beyond Movement Today", and the link is `/athlete/today`.
- `PointsEarned`: sent for coach awards, the package bonus and the monthly bonus. The link is `/athlete/points`.

**Operator commands:** `points-preview` (read-only; shows imported packages for reference, which never count);
`points-backfill-dry-run` and `points-backfill` (needs `Points__Confirm=BACKFILL-POINTS`).

## The coach cancels a pending package request (soft delete)

**Added.** `POST /api/v1/purchases/{id}/cancel` (Admin only, no body) returns the purchase as
`PackagePurchaseResponse` with `paymentStatus: "Cancelled"`, `cancelledAtUtc` and
`cancelledByUserId` (both new, nullable, null unless cancelled).

- The purchase must be `Pending`. A `Paid` one answers `409 PURCHASE_ALREADY_PAID`; cancelling
  an already cancelled one succeeds again with the same timestamp (idempotent).
- The row is kept, so the request stays in history. A cancelled purchase can't be marked paid,
  revised or reminded: `409 PURCHASE_CANCELLED`.
- `PurchasePaymentStatus` gains `Cancelled`. To keep older app versions working, cancelled
  purchases appear **only** when asked for: `GET /purchases?status=Cancelled`. The unfiltered list
  and `GET /me/purchases/current` leave them out, so the athlete can request a package again.
- Recorded in the audit log as `PackagePurchaseCancelled`.

## Opening balance (All Time only)

**Added.** `FinanceSummaryResponse.openingBalanceMinor`: what the coach had before the app. Non-zero
only for `period=AllTime`, where it is already included in `netMinor` (income - expenses +
opening balance). Weekly, Monthly and Yearly are unchanged (0). Set by the operator command
`set-opening-balance`; there is no endpoint to change it.

## Parent accounts and monthly follow-up calls

**Added.** Role `Parent` (`user.role` in auth responses). A parent has their own login, is linked to
one or more athletes (and an athlete may have several parents), and acts **for one child at a
time**: send the child's athlete profile id in the **`X-Athlete-Id`** header. With it, a parent may
call (as that child, with every athlete rule applying):
`GET /scheduling/session-types`, `GET /scheduling/session-types/{id}/availability`,
`POST /scheduling/bookings`, everything under `/sessions` (list, upcoming, detail, cancel,
reschedule, calendar and meeting links), `/me/observation-requests/**`, `/me/purchases/**`,
`GET /payments/instapay-instructions`, `GET /catalogue`, `GET /me/packages`, `GET /me/package`,
`GET /me/packages/{id}/sessions`, `GET /me/announcements`, `/me/follow-up-requests/**`.
Without the header: 400 `ATHLETE_REQUIRED`; a child they are not linked to: 404 `ATHLETE_NOT_FOUND`.
As themselves (no header): `/auth/**`, `/notifications/**`, `GET /me/badges` (`unreadMessages`
always 0), `GET /parent/children`, `GET|PUT /parent/me`. **Every other endpoint** (chat, session
notes / tasks, the athlete profile, quotes, attendance, every coach endpoint) is 403
`PARENT_NOT_ALLOWED`.

**Added.** Parents on an athlete (Admin): `GET /athletes/{athleteId}/parents` (`Linked` then
`Invited`), `POST /athletes/{athleteId}/parents { email }` (invites by email, or links an existing
parent account at once; 409 `EMAIL_NOT_A_PARENT` for an athlete's or the coach's address),
`DELETE /athletes/{athleteId}/parents/{parentUserId}`, `DELETE
/athletes/{athleteId}/parents/invitations/{invitationId}`. `GET /invitations` lists athletes'
invitations only. `GET /invitations/validate` returns `role` (`Athlete` or `Parent`); a parent
registers through the same `/auth/register`, then completes their profile with `PUT /parent/me {
fullName, phone? }`.

**Added.** Monthly follow-up calls. Parent (as the child): `POST /me/follow-up-requests {
requestedStartUtc, note? }` - 30 minutes, online, free; from tomorrow on (400
`FOLLOW_UP_TOO_SOON`); one pending or accepted per child per calendar month (409
`FOLLOW_UP_MONTH_TAKEN`); an athlete is 403 `PARENT_ONLY`. `GET /me/follow-up-requests`, `POST
/me/follow-up-requests/{id}/cancel`. Admin: `GET /follow-up-requests?status=Pending|Accepted|Declined|Cancelled`,
`GET /follow-up-requests/{id}`, `POST /follow-up-requests/{id}/accept { startUtc? }` (makes a
session), `POST /follow-up-requests/{id}/decline`. Responses: `{ id, athleteId, athleteName,
parentUserId, parentName, requestedStartUtc, durationMinutes, note, status, sessionId,
createdAtUtc, resolvedAtUtc }`.

**Added.** `SessionResponse.bookedByParentName`: the parent who booked the session for the athlete,
or null (booked by the athlete, the coach, or in Calendly directly). On every session read.

**Added.** `DeliveryType` `FollowUpCall`: never consumes a package session, and is left out of the
athlete's own session lists (a parent acting for the child sees it). `SchedulingActor` `Parent`.

**Added.** Notification types `ParentLinked`, `FollowUpRequested` (coach), `FollowUpAccepted`,
`FollowUpDeclined` (parent). Parents also receive a copy of their child's `SessionBooked`,
`SessionRescheduled`, `SessionCancelled`, `SessionReminder`, `OneSessionRemaining`,
`PackageDepleted`, `PaymentConfirmed`, `PaymentReminder`, `ObservationAccepted`,
`ObservationDeclined` and `Announcement`, the body prefixed with the child's name and the link
rewritten from `/athlete/...` to `/parent/...?athlete={athleteId}` (`/parent?athlete={id}` for
Home). Never chat.

## Weeks run Sunday to Saturday; weekly booking reminder on Saturday

**Changed.** The week starts on **Sunday**, not Monday. `Weekly` on the dashboard and the finance
summary is now the current Sunday-to-Saturday week in the coach's zone (it was Monday to Sunday).
No request or response shape changed.

**Changed.** `WeeklyBookingReminder` goes out on **Saturdays** at 10:00 Cairo time, the day before
the week starts (weeks run Sunday to Saturday). "Nothing booked" now means no scheduled session
starting in the coming Sunday-to-Saturday week. No request or response shape changed.

## "Beyond Movement Today" sheet upload and riddle answers

**Added.** `POST /quotes/import` (Admin), `multipart/form-data` with one `file` field: the coach's
Excel sheet (.xlsx, up to 5 MB). The first sheet's header row names a `Content` column and,
optionally, a column whose header contains "answer" and an `Author` column; without a header,
column A is the text and column B the answer. New rows join the rotation in sheet order; a text
she already has (ignoring case and spacing) is skipped. Returns `{ added, alreadyThere, problems:
[{ row, message }] }`. A file that is not a workbook is 400 `VALIDATION_FAILED`.

**Added.** Quotes take an optional `answer` (a riddle's answer, max 200), for the coach only.
`QuoteResponse` and `GET /quotes/today` carry `answer`; `GET /me/quote` never does. `PUT
/quotes/{id}` is a full replacement, so send `answer` again or it is cleared.

## Announcements, "Beyond Movement today" for everyone, the weekly booking reminder

**Added.** Announcements. Admin: `GET /announcements` (live first, newest first, then up to 30
expired ones), `POST /announcements` with `{ text, expiresAtUtc? }` (text required, max 500;
`expiresAtUtc` in the future, at most 30 days away, default 24 hours from now), `PUT
/announcements/{id}` (same body), `POST /announcements/{id}/end` (takes it down now) and `DELETE
/announcements/{id}`. Responses are `{ id, text, createdAtUtc, updatedAtUtc, expiresAtUtc, isLive
}`; unknown or another coach's id is 404 `ANNOUNCEMENT_NOT_FOUND`. Posting one notifies every
active athlete (notification type `Announcement`). Athlete: `GET /me/announcements` returns the
live ones, `[{ id, text, createdAtUtc, expiresAtUtc }]`, newest first.

**Added.** Quotes take an optional `showOn` (`yyyy-MM-dd`, the coach's calendar): that day's text,
kept out of the rotation. `QuoteResponse` carries `showOn`. `GET /quotes/today` (Admin) returns `{
quoteId, text, author, date, source }`, `source` being `Scheduled`, `Rotation` or `BuiltIn`.

**Changed.** `GET /me/quote` is no longer random: every athlete of a coach gets the same text all
day (a quote dated today, else her undated quotes one a day in turn, else a built-in quote, the
list the app used to hold). It now always answers 200; the 204 is gone.

**Changed.** `GET /sessions/upcoming` keeps a session until it **ends**, not until it starts.

**Added.** Notification type `WeeklyBookingReminder`: Sundays 10:00 Cairo time, to active athletes
with nothing booked for the next 7 days who have not turned session reminders off. Links to
`/athlete/book`.

---

## The coach's monthly report

**Added.** `GET /reports/monthly/link?month=YYYY-MM` (Admin) returns `{ path, pagePath, month }`:
signed paths, valid for a day and needing no sign-in, to the report as an Excel workbook
(`/reports/monthly/{month}.xlsx`) and as a printable web page (`/reports/monthly/{month}.html`).
`month` defaults to the coach's current month (the month so far); a future or malformed month is
400 `VALIDATION_FAILED`. `POST /reports/monthly/email?month=` emails the report (HTML body plus the
.xlsx attached) to the signed-in coach; 503 `REPORT_EMAIL_FAILED` if the provider refuses. A job
emails every coach last month's report at 08:00 Cairo time on the 1st.

---

## The coach's quotes

**Added.** The coach writes motivational quotes and the athlete's Home shows one at random.
Admin: `GET /quotes` (plain array, newest first), `POST /quotes`, `PUT /quotes/{id}`,
`DELETE /quotes/{id}`, body `{ text, author? }` (text required, max 500; author max 100).
Unknown or another coach's id is 404 `QUOTE_NOT_FOUND`. Athlete: `GET /me/quote` returns
`{ text, author }` picked at random, or **204** when the coach has none.

---

## A paused athlete keeps the app; only booking is closed

**Behaviour change.** A paused athlete can now sign in (password or Google), refresh and use the
app. Pausing no longer revokes their sessions. `POST /scheduling/bookings`,
`POST /sessions/{id}/reschedule`, `POST /me/observation-requests` and
`PUT /me/observation-requests/{id}` answer a paused athlete with **403 `BOOKING_PAUSED`**
("Your account is paused, so booking is closed for now..."). `ACCOUNT_PAUSED` is no longer
returned for a paused account.

---

## A session's video meeting link, fetched when missing

**Added.** `GET /sessions/{id}/meeting-link` returns `{ url }`: the Zoom or Google Meet join link,
or `null` when the session has none. Calendly creates a Zoom meeting a moment after the booking,
so a session can be saved before its link exists; this asks Calendly for that one event and keeps
the link on the session (`meetingUrl`). Same ownership rules as `GET /sessions/{id}`.

---

## The athlete is told about everything the coach arranges ahead

**Behaviour, no shape change.** An observation the coach records with `POST /sessions/observations`
for a future date now notifies the athlete, as `POST /sessions/manual` and the coach's Calendly
booking already do. The message names the kind, for example "Your online observation is booked
for ..." or "Your match observation is booked for ...". One recorded after it happened is not
announced.

---

## The coach books Calendly slots for an athlete

**Additive.** `POST /scheduling/athletes/{athleteProfileId}/bookings` (Admin only) is the same
booking as `POST /scheduling/bookings`, made by the coach for an athlete. It is a real Calendly
booking in the athlete's name, so the slot is taken there.

- Same body, `Idempotency-Key` and errors. Use `GET /scheduling/session-types` and
  `/availability` to pick the slot, exactly as the athlete's Book screen does.
- The athlete is notified that it is booked.
- The one-booking-without-a-package rule does not apply to the coach.
- For a time outside Calendly, the coach uses Record Session (`POST /sessions/manual`), which is
  not in Calendly.

---

## One booking without a confirmed package

**New refusal.** `POST /scheduling/bookings` answers `409 PACKAGE_REQUIRED_TO_BOOK_MORE` when the
athlete has **no active package** and already holds **one** scheduled booking (observations do
not count).

- A new athlete can book one session while their payment is being confirmed. Once the coach
  confirms a package, booking is open again.
- Retrying a booking with the same `Idempotency-Key` still returns the original session.
- Rescheduling is unaffected. Calendly's own booking page is outside the app and is not limited.
- The app shows the message as it comes: "You can book more sessions once your package payment
  is confirmed."

---

## Observations on the package report

**Additive, one field now nullable.** An observation the coach chose not to deduct still shows on
the package it happened during, so the report can read "4 sessions and 3 observations".

- When an observation is marked **attended without deducting**, it is filed under the athlete's
  active package, if they have one. It takes no position and changes no balance.
- `GET /packages/{id}/sessions` and `GET /me/packages/{id}/sessions` list these observations
  too. On these rows `consumedPackagePosition` is `null` (**now nullable**), and the list's
  `totalCount` no longer equals `usedSessions`. Rows also carry `observationKind`.
- Every purchased package returns `observationsAttended`, the number of these observations.
  Observations that did deduct are counted in `usedSessions`.
- The deduct choice is unchanged. It stays the coach's to make, and the app now starts it at
  **off** for observations.

---

## The coach adds face-to-face and online sessions herself

**Additive.** `POST /sessions/manual` (Admin only) adds a session arranged outside Calendly, on
WhatsApp or in person.

- Body: `athleteProfileId`, `startUtc`, `endUtc`, `deliveryType` (`FaceToFace` or `Online`,
  required), `locationOrPlatform` (optional). Same date rules as `POST /sessions/observations`.
  Returns `201` with the session.
- It is never in Calendly, so Calendly does not block that time.
- Marking it attended deducts one session, like any other session.
- It can be cancelled (`POST /sessions/{id}/cancel`) but not moved. To change the time, cancel it
  and add a new one. Its `rescheduleUrl` is `null`.
- A session still to come notifies the athlete: "Your face-to-face session is booked for ...".
- Observations keep their own endpoint. The app's "Add session" screen offers all four:
  Face to Face Session, Online Session, Match Observation and Online Observation.

---

## Observation planning: a week's notice, match or online, calendar, 2-day reminder

**Additive, plus one new refusal.** Observations still never go to Calendly: the athlete asks, the
coach accepts, and the session appears in the app's schedule.

- **A week's notice.** `POST /me/observation-requests` and an athlete's `PUT` that **changes the
  date** answer `400 OBSERVATION_NOTICE_TOO_SHORT` unless `requestedStartUtc` is at least 7 days
  away. Editing other fields of a request whose match is now closer still works. The Admin's own
  edits and acceptances are not bound.
- **Match or online.**
  - `kind: "Match" | "Online"` is accepted on the athlete's request, on the athlete's edit, and on
    the Admin's `POST /sessions/observations`. Omitted means `Match`.
  - Requests return `kind`.
  - Every session returns `observationKind` (`Match` or `Online` for an observation, `null`
    otherwise). Existing observations are `Match`.
- **Add to calendar.** `GET /sessions/{id}/calendar-link` (the session's Admin or its athlete)
  returns `{ path }`. Prefix it with the API's address and open it in the browser. It is a signed
  `.ics` link, valid for a day, needing no sign-in, so the phone's calendar app can open it.
  iPhone, Android and desktop calendars offer to add the event.
- **2-day reminder.** The Admin gets "Observation in two days" 48 hours before an accepted
  observation, on top of the usual 24-hour and 1-hour reminders. It respects the
  session-reminders switch.
- The coach's "Observation requested" notification now says whether it's a match (with the
  location) or online.

---

## Rescheduling in the app, and counters of the athlete's own changes

**Additive.** Athletes, and the Admin, can now move a session without Calendly's reschedule page.
The coach sees how often an athlete cancels or reschedules.

### `POST /api/v1/sessions/{id}/reschedule`

**How to use it**
1. Take the session's new **`eventTypeId`** (null for an observation).
2. Pick a time from `GET /scheduling/session-types/{eventTypeId}/availability`.
3. Send `{ startUtc, timeZone, locationKind?, location? }`, exactly as for a booking, with an
   `Idempotency-Key` header.

**What happens**
- The new time is booked first, then the old one is cancelled in Calendly. If the old one can't be
  cancelled, the new booking is undone and the call answers `503`, with nothing changed.
- `201` returns the **new** session, with a new id. The old one becomes `Cancelled` with the reason
  "Rescheduled".
- The coach is notified "Session rescheduled" (the person who moved it is not).
- A retry with the same key returns the same new session.

**Errors**
- `409 CHANGE_WINDOW_CLOSED`: an athlete inside 24 hours. The Admin is never bound by it.
- `409 SESSION_NOT_RESCHEDULABLE`: the session is not scheduled, or is an observation.
- `409 SLOT_UNAVAILABLE`: the time has gone.

`GET /scheduling/session-types` and `/availability` are now open to the Admin too, so the coach
moves sessions the same way. Use this instead of opening Calendly's reschedule link
(`GET /sessions/{id}/reschedule`), which still works but bypasses the rule and is counted as the
athlete's change.

### `GET /api/v1/athletes/{id}/session-changes` (Admin)

```jsonc
{
  "cancellations": { "total": 2, "thisPackage": 1, "late": 1, "outsideApp": 1 },
  "reschedules":   { "total": 3, "thisPackage": 2, "late": 0, "outsideApp": 0 },
  "packageStartedAtUtc": "2026-11-02T10:00:00Z"
}
```

- **Only the athlete's own changes count**, never the coach's.
- `late`: made within 24 hours of the session.
- `outsideApp`: made through Calendly's own email links. Calendly now reports whether the invitee
  or the host cancelled.
- `thisPackage`: counts since the athlete's latest package began.
- Changes made since notifications went live are included. Earlier ones can't be attributed.

### The coach's notifications say how

A late change by the athlete is titled **"Late cancellation"** or **"Late reschedule"**. One made
through Calendly ends "- through Calendly, not the app." It is flagged and counted only: no session
is deducted.

### Fixed on the way

A reschedule on Calendly's own page used to record both a cancellation and a reschedule, which
notified "Session cancelled" before "Session rescheduled". Now it is one reschedule.

---

## Availability answers a window that has already begun

**Behaviour change, no shape change.** `GET /scheduling/session-types/{id}/availability`
used to refuse with `400 AVAILABILITY_RANGE_INVALID` any `fromUtc` in the past. The app fixes its
window when the Book screen opens, so a fetch made later, such as the refresh straight after a
successful booking, was refused, and the athlete saw an error next to their confirmed booking.

- A window that has **already begun** is now answered from now. Past slots are never offered.
- Still refused: a window that ends in the past, is backwards, spans more than 7 days, or has no
  UTC offset.
- Slots are also returned faster: the two Calendly calls behind it now run together.

---

## Athletes may cancel or reschedule only up to 24 hours before a session

**Additive field, new refusal.** Every session now carries
`athleteChangeDeadlineUtc`, which is the start minus 24 hours.

- `POST /api/v1/sessions/{id}/cancel` and `GET /api/v1/sessions/{id}/reschedule` answer
  **`409 CHANGE_WINDOW_CLOSED`** when an **athlete** calls them after that deadline. Nothing is
  changed in Calendly or here.
- The Admin is never bound by it.
- Cancelling an already-cancelled session still succeeds, inside the window too, so a repeated
  tap stays harmless.

The app should hide Cancel and Reschedule for the athlete once `now >= athleteChangeDeadlineUtc`
and say why. Calendly's own emailed cancel and reschedule links bypass this API, so set the same
minimum notice in Calendly's event settings.

---

## Notifications and chat

**Additive. No existing shape changed.** Seventeen new routes, plus notifications raised by things
that already happen. The regenerated `openapi.yaml` differs from the last one only by additions
(the previous file had been hand-edited; it is generated again now).

### Notifications Centre — both roles, own notifications only

| Route | What it does |
|---|---|
| `GET /api/v1/notifications?before=&limit=` | Newest first. Keyset-paged: pass `nextCursor` back as `before`; `null` at the end. `limit` 30, max 100. `unreadCount` is the badge across all pages. |
| `POST /api/v1/notifications/{id}/read` | Mark one read. Idempotent. Call on tap, then navigate to its `link`. |
| `POST /api/v1/notifications/read-all` | Mark all read. |
| `POST /api/v1/notifications/clear` | Clear All. **Confirm first** (UI document). Hidden, not deleted. |
| `GET` / `PUT /api/v1/notifications/preferences` | `pushEnabled`, `emailEnabled`, `sessionRemindersEnabled`. Defaults all `true`. PUT is a full replacement. |
| `GET /api/v1/me/badges` | `{ unreadNotifications, unreadMessages }` — the bell and the Messages badge in one read. Call at start, on every resume, and every ~30 s while open. |

Each notification has `type`, `title`, `body`, `link`, `subjectId`, `createdAtUtc`, `readAtUtc`.
**`link` is an app path for the caller's role** — `/admin/schedule/{sessionId}`,
`/athlete/sessions/{sessionId}`, `/admin/athletes/{athleteUserId}`, `/admin/profile/payments`,
`/athlete`, `/athlete/buy`, `/admin/profile/observation-requests/{id}`,
`/athlete/observation-requests/{id}`, `/admin/messages/{athleteUserId}`, `/athlete/messages`.
Navigate to it as it is.

`type` is one of `SessionBooked`, `SessionRescheduled`, `SessionCancelled`, `SessionReminder`,
`ChatMessage`, `OneSessionRemaining`, `PackageDepleted`, `PurchaseRequested`, `PaymentConfirmed`,
`PaymentReminder`, `ObservationRequested`, `ObservationAccepted`, `ObservationDeclined`. Pick an
icon per type; treat an unknown future type as generic.

### What raises them

| Event | Athlete | Admin |
|---|---|---|
| Session booked / rescheduled / cancelled (Calendly or the app) | ✓ | ✓ |
| Session in 24 h and in 1 h (skipped if booked inside that window) | ✓ | ✓ |
| A session consumed leaves 1 / 0 in the package | one left · renew | package completed (0 only) |
| Athlete chooses a paid package | | ✓ (+ email) |
| Admin confirms payment | ✓ (+ email) | |
| **New:** `POST /api/v1/purchases/{id}/remind` (Admin) | ✓ (+ email) | |
| Athlete requests an observation | | ✓ |
| Admin accepts / declines it | ✓ | |
| New chat message — once per unread burst | ✓ | ✓ |

**Nobody is told about their own action** — the athlete who cancelled is not notified of the
cancellation. Every event is deduplicated: retries, double taps and replayed webhooks notify once.

`POST /purchases/{id}/remind` answers `202` with `{ purchaseId, remindedAtUtc }`. At most one
reminder per purchase per day reaches the athlete; repeating it the same day is a harmless `202`.
`409 PURCHASE_ALREADY_PAID` once paid.

**Email** goes only for the five types marked above (the client's "important ones"), and only if
`emailEnabled`. Its button links to `Email__AppUrl` + `link`.

### Web Push

Standard Web Push with VAPID — works for the installed PWA on iPhone (iOS 16.4+), Android and
desktop. No Firebase.

| Route | |
|---|---|
| `GET /api/v1/notifications/push/public-key` | `{ publicKey }` for `PushManager.subscribe({ applicationServerKey })`. **`503 PUSH_UNAVAILABLE`** when the server has no keys — hide the push switch. |
| `PUT /api/v1/notifications/push/subscription` | Body: `PushSubscription.toJSON()` — `{ endpoint, keys: { p256dh, auth } }`. `204`. Call after every sign-in. A device registered to another user moves to the caller. `400 PUSH_SUBSCRIPTION_INVALID` for a non-https endpoint. |
| `POST /api/v1/notifications/push/unsubscribe` | `{ endpoint }`. `204`. Call **before** signing out. Only removes the caller's own. |

The push payload (JSON text) is `{ title, body, link, notificationId, tag }`. Show
`title`/`body`, use `tag` as the notification tag (chat collapses per conversation), and on click
open `link`. A chat message read in the app within ~10 s is never pushed.

### Chat — one conversation per athlete, text, voice notes, photos

**No socket.** Production's API Gateway cannot carry WebSockets. An open thread polls
`GET …/messages?after={highest sequence}` every few seconds; push covers a closed app.

| Route | Role | |
|---|---|---|
| `GET /api/v1/chat/conversations` | Admin | Conversations with messages, newest first. `counterpartName` is the athlete. |
| `GET /api/v1/chat/conversations/athletes/{athleteUserId}` | Admin | The conversation with that athlete, **created on first open** — the "Open Chat" button. |
| `GET /api/v1/chat/conversation` | Athlete | Their own conversation, created on first open. |
| `GET /api/v1/chat/conversations/{id}` | both | One conversation. |
| `GET /api/v1/chat/conversations/{id}/messages` | both | No cursor: latest page. `before={seq}`: older (scroll up). `after={seq}`: newer (poll). Never both. Oldest first within a page. `counterpartReadUpTo` drives "Seen". |
| `POST /api/v1/chat/conversations/{id}/messages` | both | Send. `201` new, **`200` when the same `clientMessageId` was already stored** — so retry a timed-out send with the same id. |
| `POST /api/v1/chat/conversations/{id}/read` | both | `{ upToSequence }` — the highest on screen. Clears the unread count and that conversation's chat notifications. |
| `POST /api/v1/chat/conversations/{id}/attachments` | both | `{ kind: Voice|Image, contentType, sizeBytes }` → pre-signed PUT. |

Sending:

- `clientMessageId` — a UUID made **once per message**, before the first attempt. Reusing it for
  different content is `409 CHAT_CLIENT_MESSAGE_ID_REUSED`.
- `kind: "Text"` with `text` (1–4000 after trimming).
- `kind: "Voice"` / `"Image"` with `attachmentId`; voice also `durationMs` (1–300000) and
  optionally `waveform` (≤ 64 ints, 0–255).

Uploads use the session-note pattern: request → PUT to `uploadUrl` with exactly
`requiredHeaders` and **no Authorization header** → send the message. Voice: `audio/mp4`
(Safari's recorder), `audio/webm`, `audio/ogg`, `audio/mpeg`, `audio/aac`; parameters such as
`;codecs=opus` are dropped and `requiredHeaders` says the exact type to PUT. Images: JPEG, PNG,
WebP — downscale first. 10 MB max. The file is verified when the message is sent:

| Code | Meaning |
|---|---|
| `409 CHAT_ATTACHMENT_UPLOAD_PENDING` | The PUT has not landed yet. Retry the send. |
| `422 CHAT_ATTACHMENT_UPLOAD_INVALID` | Wrong size, type or file signature. Discarded — upload again. |
| `404 CHAT_ATTACHMENT_NOT_FOUND` | Expired, someone else's, or already sent. |
| `400 CHAT_ATTACHMENT_KIND_MISMATCH` | A photo sent as Voice, or the reverse. |
| `415 CHAT_ATTACHMENT_TYPE_UNSUPPORTED` / `413 CHAT_ATTACHMENT_TOO_LARGE` | At request time. |

A message's `attachment.url` is a short-lived GET (15 min) — fetch it without the API token and
re-read the page for a fresh one. **`url` is `null` when storage is unreachable**; show the
message with the file unavailable.

Previews never carry content for media: a list row or push says "Voice note" or "Photo".

### Deployment

- New tables: `Notifications`, `PushSubscriptions`, `NotificationPreferences`, `Conversations`,
  `ChatMessages`, `ChatAttachments`; new column `SchedulingChanges.InitiatedByUserId`. The
  migration marks every existing scheduling change as published, so the first run does not
  announce past bookings.
- New configuration: `Push__Vapid__PublicKey`, `Push__Vapid__PrivateKey` (secret),
  `Push__Vapid__Subject` (`mailto:`). Generate with `dotnet run --project src/BeyondMovement.Api -- vapid-keys`.
  All three or none — half a pair stops the API at startup. Without them push is skipped and
  everything else works. Optional `Chat__PushDelaySeconds` (default 10).
- Recurring jobs: scheduling-change notifications every minute, reminders every 15 minutes, chat
  upload cleanup every 30 minutes.

---

## Sync Calendly runs now: `POST /api/v1/scheduling/refresh` returns `200` with counts

**Breaking for the response shape.** Before, the endpoint queued the work and answered `202` with
an empty body, so the app re-read the schedule before the sync had finished and the Admin saw no
change. Now the comparison runs while the request waits and the response says what happened.

| Response | Body | When |
|---|---|---|
| `200` | `CalendlySyncSummary` `{ inviteesSeen, created, updated, cancelled, unmatched }` | the run finished; the sessions endpoints already show it |
| `503` `CALENDLY_UNAVAILABLE` | problem | Calendly not configured or not reachable; nothing changed |

`unmatched` is what needs a person: most often a booking made with an email that belongs to no
athlete, which never becomes a session.

## Invitation email failures: `502 INVITATION_EMAIL_FAILED`

**New error code; no request or response shape changed.** Before, an email provider failure while
creating or resending an invitation produced an untyped 500, although the invitation had been
saved. Now it is a typed problem the app can explain.

| Endpoint | When | Response |
|---|---|---|
| `POST /api/v1/invitations` | invitation saved, email not sent | `502` `INVITATION_EMAIL_FAILED` |
| `POST /api/v1/invitations/{id}/resend` | new code saved, email not sent | `502` `INVITATION_EMAIL_FAILED` |
| `POST /api/v1/auth/forgot-password` | reset email not sent | unchanged: always `200` |

Forgot password keeps answering 200 on purpose: an error only for real accounts would reveal which
addresses have one. The failure is logged on the server.

### For the app

- Show the problem's `message` (or: "The invitation was saved, but the email couldn't be sent. Try
  again in a few minutes.") and keep the form filled in so the Admin can resend.
- Sending again to the same address is safe: it replaces the pending invitation's code instead of
  creating a second invitation.

---

## Password-reset email links into the PWA

**No request or response shape changed. The link inside the email did.** The app launches as a
PWA, and a `beyondmovement://` link only opens an installed native app, so a PWA user would have
received a link that does nothing.

| | Before | Now |
|---|---|---|
| Link in the reset email | `beyondmovement://reset-password?token=…` | `https://app.beyondmovementbyn.com/reset-password?token=…` |
| Development | the same custom scheme | `http://localhost:8080/reset-password?token=…` (the local PWA) |
| Where it is set | `App:PasswordResetUrlTemplate` | unchanged; only the default moved |

The token is URL-encoded in the link exactly as before; decode it before posting it to
`POST /api/v1/auth/reset-password`. Only the description of `POST /auth/forgot-password` changed in
`openapi.yaml`.

### For the app

- **Web (PWA):** `/reset-password?token=` is already a route; nothing to change.
- **Android and iOS:** the link now opens the PWA in the browser, where the reset completes. To
  open it in the installed app instead, register `app.beyondmovementbyn.com/reset-password` as an
  Android App Link and an iOS Universal Link. The existing `beyondmovement://` handler no longer
  receives anything from the backend.

---

## Web refresh-token cookie — opt-in `X-Token-Transport: cookie`

**Not breaking for the native apps. No Flutter change needed for Android or iOS.** A request
without the new header behaves exactly as before: the refresh token is in the request and response
JSON. Only the web app opts in.

| Change | Where |
|---|---|
| New optional request header `X-Token-Transport` (only value: `cookie`) | `POST /auth/login`, `/auth/google`, `/auth/register`, `/auth/refresh`, `/auth/logout`, `/auth/change-password`, `/auth/reset-password` |
| `refreshToken: string` → `string \| null` (still always present) | `AuthResponse`. Null only with cookie transport |
| `refreshToken` → nullable; the body itself is optional | `RefreshRequest`, `LogoutRequest`. Ignored with cookie transport |
| New error `400 TOKEN_TRANSPORT_UNSUPPORTED` | The header was sent with any value other than `cookie` (including empty) |
| New error `403 ORIGIN_NOT_ALLOWED` | Cookie transport from a missing or untrusted `Origin` |

### With `X-Token-Transport: cookie`

- The refresh token travels **only** in the cookie `__Secure-bm_refresh`
  (`HttpOnly; Secure; SameSite=Strict; Path=/api/v1/auth`, no `Domain`, `Max-Age` = the token's
  lifetime). The JSON carries `"refreshToken": null`, and scripts cannot read the cookie.
- Login, Google and register set the cookie. Refresh reads it and replaces it. Logout reads it,
  ends that sign-in and expires it. A successful password change or reset also expires it.
- The request must come from a trusted web origin (the CORS list) and be credentialed
  (`withCredentials: true`).

### Refresh failures and the cookie

**A refresh only ever replaces the cookie, and only on `200`.** No failure sends a `Set-Cookie`.
A deletion would remove whatever cookie the browser holds when the response *arrives*. That could be
a newer cookie, written by another tab's sign-in or refresh after this request left with an older
one. Nothing is lost by leaving a dead cookie in place: the server keeps a revoked, expired, replayed
or unknown token invalid, whatever the browser holds.

| Refresh answer | Cookie | Web app (Phase 4C) |
|---|---|---|
| `200` | Replaced with the new token | Keep the new access token in memory |
| `401 REFRESH_SUPERSEDED` | Left alone | Retry once |
| `401 INVALID_REFRESH_TOKEN` | Left alone | Retry once |
| `403 ACCOUNT_PAUSED` | Left alone | End the session; show the paused state |
| `400 TOKEN_TRANSPORT_UNSUPPORTED`, `403 ORIGIN_NOT_ALLOWED` | Left alone | Configuration error; do not retry |

**Bounded retry, required in the web app.** On `REFRESH_SUPERSEDED` or `INVALID_REFRESH_TOKEN`,
retry the refresh **once**. The browser then sends whatever cookie it holds at that moment, which
may be a newer one written by another tab. If the retry fails as well, end the web session: drop the
access token and go to Login. Never retry more than once. The worst case is then two refresh calls,
and there is no loop: a browser holding only a dead cookie gets two 401s and the Login screen.

The cookie is still expired by explicit sign-outs: logout, and in cookie mode a successful password
change or reset.

**Native apps:** a request without the header never reads or sets a cookie and never checks
`Origin`. The new nullable types mean nothing to them, because they always receive a token.

---

## Refresh rotation is atomic — new `401 REFRESH_SUPERSEDED`

**Not breaking. No Flutter change needed.** The request and every success response of
`POST /api/v1/auth/refresh` are unchanged. One new error code exists, still as a `401`.

| Change | Where |
|---|---|
| New error code `REFRESH_SUPERSEDED` (401) | `POST /auth/refresh`; added to the `ApiProblemDetails.errorCode` enum |

A refresh token now succeeds **exactly once**, however many requests present it at the same
moment. Before, several simultaneous refreshes with one token could all succeed, each issuing its
own replacement.

What a spent token gets now:

| Presented | Response | Effect |
|---|---|---|
| Within 10 seconds of being spent by another request | `401 REFRESH_SUPERSEDED` | Nothing issued, nothing revoked. The other request's new token stays valid |
| Later than that | `401 INVALID_REFRESH_TOKEN` | Treated as a replay, as before: every token in the family is revoked |

**What the app does today is already correct.** The interceptor sends one refresh per 401 burst, so
it never races itself. If it does get `REFRESH_SUPERSEDED`, it treats it like any other refresh
`401` and signs out, which is safe. Nothing is revoked, so other devices are unaffected.

A client that keeps one shared token store can do better later: on `REFRESH_SUPERSEDED`, re-read the
store, because the winning request may already have written the new token there, and retry once
with it. That matters for browser tabs sharing a session. Native apps need nothing.

**Logout ends the sign-in, not just one token.** `POST /api/v1/auth/logout` takes the same request
and still returns `204`. It now revokes every token from the same sign-in as the presented one. In
normal use that is still only the presented token, because the older ones are already spent. It
differs only when a refresh of that token races the logout: the refresh's new token is revoked too,
instead of outliving the logout. Other sign-ins (other devices) are unaffected.

Password change, password reset, pause and logout no longer race a refresh. Whichever request the
server handles first, once the operation returns there is no refresh token left that should have
been revoked. The two can no longer deadlock, either. Before this, a deadlock showed up as an
occasional `500`.

---

## Sports catalogue — athlete sport is picked from a list

**BREAKING for writes. Flutter must migrate.** `POST /athletes/me/profile` no longer accepts
`sport` (free text). It requires **`sportId`**, the id of an entry from the new `GET /sports`.
A body that still sends only `sport` is refused with `400 VALIDATION_FAILED` under
`errors.SportId`. Reads are additive: every response that had `sport` still has it, as the
display name, and gains `sportId` beside it.

| Change | Where |
|---|---|
| New: the sports catalogue | `GET /api/v1/sports` (any signed-in user, Admin or Athlete) |
| `sport: string` **removed**, `sportId: uuid` **required** | `CompleteProfileRequest`: `POST /athletes/me/profile` |
| `sportId: uuid \| null` added before `sport` | `AthleteProfileResponse`: `GET` and `POST /athletes/me/profile` |
| `sportId: uuid \| null` added before `sport` | `AthleteListItem`: `GET /athletes` |
| `sportId: uuid \| null` added before `sport` | `AthleteDetail`: `GET /athletes/{id}` |

### `GET /api/v1/sports`

A plain array, not paged, already in display order: **alphabetical, with `Other` always last**.
Show it as it arrives, and don't re-sort it.

```json
[
  { "id": "0b6f3c1e-58a2-4d7e-9c41-2f8a6e1d3b70", "name": "Artistic Swimming" },
  { "id": "3d9a5f12-7c4e-4a8b-b1f6-5e2d8c9a0f47", "name": "Athletics" },
  …
  { "id": "c6a3e9d1-2b7f-4d48-8a5c-7e3f1b9d4a26", "name": "Wrestling" },
  { "id": "f0e9d8c7-2b4a-4f61-9d3e-8c5b7a1e6d29", "name": "Other" }
]
```

- **34 sports:** Artistic Swimming, Athletics, Badminton, Basketball, Boxing, Cycling, Diving,
  Equestrian, Fencing, Fin Swimming, Football, Golf, Gymnastics, Handball, Judo, Karate, Modern
  Pentathlon, Padel, Rowing, Rugby, Sailing, Shooting, Squash, Swimming, Table Tennis, Taekwondo,
  Tennis, Trampoline, Triathlon, Volleyball, Water Polo, Weightlifting, Wrestling, Other.
- **Ids are fixed** and the same in every environment and release. The list changes only when a
  backend release adds a sport, so caching it for the session is safe.
- **`Other` is an ordinary entry.** It lets an athlete whose sport isn't listed finish
  onboarding. There is no free-text field with it. When their sport is added, the athlete picks
  it on Edit Profile.
- There is no create, edit or delete. The backend maintains the catalogue.

### `POST /athletes/me/profile`

```jsonc
{
  "fullName": "Alex Thompson",
  "dateOfBirth": "2001-04-17",
  "gender": "Male",
  "sportId": "c4a81e27-9d5f-4b3a-8e6c-1a7d9f2b5e04",   // was: "sport": "Tennis"
  "phone": "010 1234 5678"
}
```

| Sent | Result |
|---|---|
| `sportId` missing, `null` or the all-zero uuid | `400 VALIDATION_FAILED`, `errors.SportId` |
| `sportId` not in the catalogue | `400 VALIDATION_FAILED`, `errors.SportId` |
| `sportId` not a uuid (`""`, `"Tennis"`) | `400 VALIDATION_FAILED`, the unreadable-body envelope (no `errors`) |
| `sport` instead of `sportId` | `sport` is ignored, so this is the missing-`sportId` case |

It is still a full replacement: Edit Profile must send `sportId` every time, like every other
field. The response's `sport` is the catalogue's name for the saved id, not an echo of the
request.

### Reads

```jsonc
"sportId": "c4a81e27-9d5f-4b3a-8e6c-1a7d9f2b5e04",
"sport": "Tennis"
```

- **Both are null until Complete Profile.** They are null together and set together.
- **Both are non-null whenever `profileCompleted` is true.**
- `sport` is always the catalogue's current name, and the profile stores only the id.
- **Preselect the Edit Profile dropdown by `sportId`, never by matching the name.**

### Admin athlete list: unchanged behaviour

- `search` still matches the sport, now against the catalogue name: case-insensitive and on any
  part of it.
- `sort=Sport` is still alphabetical by sport name, with athletes who have no sport last. It is
  **not** the catalogue's display order, so `Other` sorts as the letter O here.
- The saved `AthleteListSort.Sport` preference is unchanged.
- Filtering by sport is not part of this change.

### Existing data

This is pre-production, so the old `sport` text column was converted and then dropped. Dev
databases are converted by migration `AddSportsCatalogue`:

- `Tennis` and `Football` map to themselves.
- `Artistic Swimmi.g`, `artistic swimmimg` and `AS` map to Artistic Swimming.
- `Hi` is cleared, and that athlete's profile is marked not completed. The app sends them back
  through Complete Profile.
- Any other value that is not a catalogue name stops the migration with the value named, rather
  than being guessed.

### What Flutter has to do

1. Fetch `GET /sports` on Complete Profile and Edit Profile. Replace the text field with a
   searchable dropdown of those names.
2. Send the chosen `sportId` in place of `sport`. Map `errors.SportId` onto the sport field.
3. Read `sportId` from `GET /athletes/me/profile` to preselect the dropdown on Edit Profile.
4. Keep rendering `sport` where a name is shown: profile, athlete card, Admin detail. Nothing
   else changes there.

---

## Session Note Image Attachments — private S3, two-phase upload

**Additive for reads, new routes for writes.** Nothing was removed or renamed. Every existing note
route keeps its path, auth and behaviour. Two response schemas gain one field each. Four Admin
routes and one athlete route are new.

| Change | Where |
|---|---|
| `attachments: SessionNoteAttachmentResponse[]` added (always present, often empty) | `SessionNoteResponse`: `GET/POST /sessions/{id}/notes`, `PUT /sessions/{id}/notes/{noteId}` |
| `attachments: SessionNoteAttachmentResponse[]` added (always present, often empty) | `AthleteSessionNoteResponse`: `GET /athletes/{id}/notes`, `GET /me/notes` |
| New: request upload | `POST /api/v1/sessions/{sessionId}/notes/{noteId}/attachments` (Admin) |
| New: complete upload | `POST /api/v1/sessions/{sessionId}/notes/{noteId}/attachments/{attachmentId}/complete` (Admin) |
| New: delete image | `DELETE /api/v1/sessions/{sessionId}/notes/{noteId}/attachments/{attachmentId}` (Admin) |
| New: refresh download URL | `GET /api/v1/sessions/{sessionId}/notes/{noteId}/attachments/{attachmentId}/download-url` (Admin) |
| New: refresh download URL | `GET /api/v1/me/notes/{noteId}/attachments/{attachmentId}/download-url` (athlete) |

### Rules

- **The Admin writes, the athlete reads.** Only the Admin can upload or delete. The athlete sees
  images on their own notes, through the same ownership path as `GET /me/notes`, and can refresh
  a download URL. No route under `/me` writes anything.
- **At most 5 images per note.** Uploads still in progress count toward the 5.
- **At most 10 MB per image** (10,485,760 bytes). An image must also be more than 0 bytes.
- **Only `image/jpeg`, `image/png` and `image/webp`.** HEIC and HEIF are refused. Re-encode to
  JPEG on the device. Re-encoding also strips EXIF and GPS data, which the backend does not do.
- **Storage is private.** The API never returns a permanent or public URL. It returns only
  pre-signed URLs: **5 minutes** for an upload, **15 minutes** for a download.
- **Reads return committed images only.** An image is committed after the API has checked the
  file that was uploaded.

### Upload flow (the image bytes never pass through the API)

```text
1. Save the note (POST /sessions/{sessionId}/notes)             → note.id
2. POST .../notes/{noteId}/attachments
     { "contentType": "image/jpeg", "sizeBytes": 734003 }
   → 201 {
       "attachmentId": "…",
       "uploadUrl": "https://…amazonaws.com/…?X-Amz-…",          // a credential: never log or store
       "uploadMethod": "PUT",
       "requiredHeaders": { "Content-Type": "image/jpeg" },
       "uploadUrlExpiresAtUtc": "…",                              // +5 minutes
       "maxSizeBytes": 10485760
     }
3. PUT the raw bytes to uploadUrl with EXACTLY requiredHeaders
   (no Authorization header, no multipart: the body is the file)
4. POST .../notes/{noteId}/attachments/{attachmentId}/complete   → 200 SessionNoteAttachmentResponse
```

`sizeBytes` must be the exact length of the bytes you PUT. `Content-Type` is part of the URL's
signature, so storage rejects the PUT if the header is different.

**Complete checks the file that actually arrived.** The object must exist and be exactly the
declared size, and no more than 10 MB. It must have the declared content type. Its first bytes
must be a real JPEG (`FF D8 FF`), PNG (`89 50 4E 47 0D 0A 1A 0A`) or WebP (`RIFF…WEBP`)
signature. The API never trusts the declared type on its own.

**Complete is idempotent.** On an image that is already committed it returns the same image with
`200`, so a retry after a timeout is safe.

### `SessionNoteAttachmentResponse`

```jsonc
{
  "id": "…",
  "sessionNoteId": "…",
  "contentType": "image/jpeg",
  "sizeBytes": 734003,
  "sortOrder": 0,                      // display order within the note, ascending
  "createdAtUtc": "…",
  "downloadUrl": "https://…",          // pre-signed GET, 15 minutes
  "downloadUrlExpiresAtUtc": "…"
}
```

Every note read signs new URLs, so a URL changes on every read. **Cache images by attachment `id`,
not by URL.** A URL has expired when storage answers `403` or the time is past
`downloadUrlExpiresAtUtc`. Then call the matching `download-url` route, which returns this same
shape with a new URL.

### Errors

| Code | Status | When |
|---|---|---|
| `UNSUPPORTED_ATTACHMENT_TYPE` | 400 | `contentType` is not jpeg, png or webp: HEIC, GIF, PDF, blank or missing |
| `ATTACHMENT_TOO_LARGE` | 400 | `sizeBytes` is ≤ 0 or > 10 MB |
| `ATTACHMENT_LIMIT_REACHED` | 409 | The note already has 5 images, committed or pending |
| `ATTACHMENT_NOT_FOUND` | 404 | The image is unknown, deleted, still pending where a committed one is needed, or on another note |
| `ATTACHMENT_UPLOAD_INVALID` | 409 | Complete failed. See below |
| `STORAGE_UNAVAILABLE` | 503 | Storage is unreachable and nothing was changed, so retry. A note read that cannot sign its image URLs returns this too |
| `SESSION_NOTE_NOT_FOUND` | 404 | The note is not on that session, the session is another coach's, or (for the athlete) the note is not theirs |

`ATTACHMENT_UPLOAD_INVALID` has two cases:

- **Nothing was uploaded yet.** The attachment stays pending. Retry the PUT while its URL is still
  valid, then complete again.
- **Any other failure:** wrong size, wrong type or signature, or the upload window has closed. The
  uploaded object is deleted and the attachment is removed. Completing it again returns `404`.
  Request a new upload.

An upload that is never completed stops counting toward the limit 15 minutes after its URL
expires, which is about 20 minutes after it was requested.

### Deleting

`DELETE .../attachments/{attachmentId}` returns `204` for a pending or committed image. The image
disappears from every read immediately. Deleting it again returns `404 ATTACHMENT_NOT_FOUND`.
**Deleting a note deletes its images.**

### Storage and cleanup (backend only, no contract impact)

- Object keys are `session-notes/{noteId}/{attachmentId}.{jpg|png|webp}`. Both ids are
  server-generated GUIDs. A key never contains a filename, name, email, phone number or any other
  PII.
- Postgres stores the metadata and the key, never the image bytes. The table is
  `SessionNoteAttachments`, added by migration `AddSessionNoteAttachments`.
- **The API never loses a storage key before its object is deleted.** Deleting an image or a note
  marks the row `Deleting`, which hides it at once. Then the object is deleted, and only after
  that succeeds is the row removed. The foreign key to `SessionNotes` is `SET NULL`, not
  `CASCADE`. So a note removed directly in the database leaves its image rows orphaned rather than
  deleted.
- The Hangfire job `session-note-attachment-cleanup` runs every 30 minutes. It handles abandoned
  pending uploads, orphaned rows and anything still `Deleting`, deleting each object first and its
  row second. If storage fails, the row is left for the next run. The bucket's lifecycle rule,
  which aborts incomplete multipart uploads after 1 day, is only a secondary safety net.
- AWS credentials are **never** configured. In ECS the SDK's default credential chain uses the
  task role `BeyondMovementECSTaskRole`.
- The bucket is supplied per deployment through `Storage__S3__BucketName` and
  `Storage__S3__Region`, and ships empty. Without it, the API runs and the attachment routes
  answer `503 STORAGE_UNAVAILABLE`. See the README section "Session note images (S3)".

---

## Phase 14c — Phone numbers are required, validated properly and stored in E.164

**Breaking for both profile saves: `phone` is now required.** No field was added, removed or
renamed. In both request schemas, `phone` moved into `required` and changed from `null | string`
to `string`. Response shapes are unchanged. `phone` also now comes back in E.164. Two existing
routes write it and three return it. They are the only places phone appears, and they are the
same as before:

| Route | Phone |
|---|---|
| `PUT /api/v1/auth/me/profile` (Admin) | written |
| `POST /api/v1/athletes/me/profile` (athlete) | written |
| `GET /api/v1/auth/me/profile`, `GET /api/v1/athletes/me/profile`, `GET /api/v1/athletes/{id}` | returned |

It is still **not** on `/auth/me`, login, refresh or the athlete list, and tests now pin that.

### Phone comes back in E.164, not as typed

```jsonc
// PUT /api/v1/auth/me/profile   { "fullName": "…", "phone": "010 1234 5678" }
{ "phone": "+201012345678" }   // before this change: "010 1234 5678"
```

The app already renders `phone` from the response rather than from what it sent, so nothing
breaks. **For display, format the E.164 value yourself**, e.g. `+20 10 1234 5678`; showing it
raw is readable, just not pretty.

### Real numbers only

Input is still free-form: digits, spaces and `+ ( ) - .`, up to 40 characters, the same as the
app's own check. It must now also be a **real number for its country**, checked with
libphonenumber (Google's numbering-plan data). Otherwise the response is the usual
`400 VALIDATION_FAILED` with one message under `errors.Phone`:

| Typed | Result |
|---|---|
| `010 1234 5678`, `+20 10 1234 5678`, `0020 10 1234 5678` | `+201012345678` |
| `+44 20 7031 3000`, `+1 (650) 253-0000`, `+971 50 123 4567` | accepted, E.164 |
| `12345`, `010 1234`, `+999 1234 5678`, `0000000000` | **400** (all passed before) |

A number **without** `+` or `00` is read as Egyptian. Any other country's number needs its
country code. The validation message says so, and the app can show it as it is.

### Required on every profile save, for both roles

`POST /api/v1/athletes/me/profile` covers both Complete Profile and every later edit.
`PUT /api/v1/auth/me/profile` is the Admin's. On both, the following are
`400 VALIDATION_FAILED` with the error under `errors.Phone` and nothing saved:

- `phone` left out of the body
- `phone: null`
- `phone: ""`
- whitespace only

A number can be changed but can no longer be cleared. **The app must collect a phone number
on Complete Profile and on both Edit Profile screens.** Until it does, Complete Profile
returns `400`, and the athlete stays on `profileCompleted: false`.

**Reads can still return `phone: null`.** The column stays nullable, and no number is invented
for an account that has none: the seeded Admin, and anyone who saved their profile before
this change. Those accounts sign in, read `/auth/me` and read their profile as before. The
next save has to include a phone. Handle a null `phone` on all three read routes, and send the
user to fill it in rather than failing.

Phone is contact data. It is **not unique**, **not verified**, and **not a way to sign in**.

### Existing data

Migration `NormalizeUserPhoneToE164` shrinks `Users.Phone` to `varchar(16)` (`+` and at most
15 digits). It removes separators, turns a leading `00` into `+`, and stores blank values as
null. A number saved in local format, like `010…`, keeps its digits and is converted to E.164
the next time that profile is saved. If a stored value has more than 15 digits, the migration
stops with an error and changes nothing. It never truncates or discards a number.

---

## Phase 14b — A purchased package carries its feature lines

**Purely additive: one new field on one existing response.** The whole contract diff is five
lines — `features` added to `PurchasedPackageResponse`, reusing the `PackageFeature` schema that
`PackageOptionResponse` and `PackagePurchaseResponse` already use. No new schema, no new endpoint,
no migration, and nothing removed or renamed.

### The problem

`PurchasedPackageResponse.includedFeatures` is a list of `PackageFeatureCode` — machine-readable,
and deliberately carrying **no display text**, because a rule must never be decided by comparing
words the coach is free to reword. That is right for deciding and useless for drawing: an app with
only `["Observations"]` cannot render the card the athlete bought without either inventing a label
from the enum name or fetching the purchase behind the package.

### What was added

```jsonc
// GET /api/v1/packages/{id}  (and every other route returning a purchased package)
{
  "includedFeatures": ["Observations"],        // unchanged — decide with this
  "features": [                                 // NEW — draw with this
    { "text": "Observation Sessions", "code": "Observations" },
    { "text": "Competition preparation", "code": null }
  ]
}
```

- **`features`** is the card as the athlete read it: every line, **in the order written**, each
  `{ text, code }`. `code` is `null` for an ordinary line and a `PackageFeatureCode` for a
  recognised one.
- **`includedFeatures` is unchanged** — same field, same values, same meaning. It remains the
  eligibility list and still carries no text.

The two describe the same package from the same moment and **neither is derived from the other**.
Read `includedFeatures` (or a line's own `code`) to decide; read `features[].text` to display.
**Never decide anything from `text`** — the coach may word a line however they like, in any
language.

### It is a snapshot, not a lookup

`features` comes from the purchase that produced the package, **not** from the catalogue entry it
was bought from. Editing, rewording, re-pricing or archiving that entry afterwards cannot change
what an existing package reports — the same guarantee `name`, `totalSessions`, `pricePaidMinor`
and `includedFeatures` have always had.

Two athletes who buy the same option either side of an edit get different cards, and that is
correct: they were sold different things.

**No display label is ever derived from `PackageFeatureCode`.** A line reading
`"Observation Sessions"` with code `Observations` comes back with that text, not with the enum
member's name.

### Often empty, and that is not an error

`features` is `[]` for every package bought **before the purchase record existed**. Those were
backfilled with an empty snapshot deliberately: the catalogue may have been edited since, so
copying it at backfill time would have fabricated a card nobody was shown. `includedFeatures` is
empty on exactly the same packages and for the same reason.

**Render such a package without a feature list**; do not treat it as a failure, and do not fall
back to the catalogue's current text.

### Where it appears

Every route that returns a `PurchasedPackageResponse`, Admin and Athlete alike, with the same
values:

| Route | Role |
|---|---|
| `POST /api/v1/athletes/{athleteId}/packages` | Admin |
| `GET /api/v1/athletes/{athleteId}/packages` | Admin (every row of the page) |
| `GET /api/v1/athletes/{athleteId}/packages/active` | Admin |
| `GET /api/v1/packages/{id}` | Admin |
| `POST /api/v1/packages/{id}/close` | Admin |
| `GET /api/v1/me/packages` | Athlete (every row) |
| `GET /api/v1/me/package` | Athlete |
| `POST /api/v1/purchases/{id}/mark-paid` → `package` | Admin |
| `POST /api/v1/sessions/{id}/attend` → `package` | Admin |

**No extra call is needed anywhere.** The app does not fetch the purchase to draw a package, and
there is no new endpoint to call. The paged history resolves the whole page's lines in one query.

### Nothing else changed

No migration: the display snapshot was already persisted. No change to `includedFeatures`, to any
purchase route, to the catalogue, or to how eligibility is decided —
`POST /me/observation-requests` still reads the codes on the active purchased package and answers
`403 OBSERVATIONS_NOT_INCLUDED` exactly as before.

---

## Phase 14 — Finance: Expenses and the summary

**Purely additive. No existing path, schema or field changed** — the regenerated contract is 425
insertions and **no deletions**. Purchases, payment confirmation and InstaPay are untouched.

Finance answers three questions now: how much came in, how much went out, what is the difference.

### NEW — the coach's expenses

```
GET    /api/v1/expenses?from=&to=&page=&pageSize=   200  paged   AdminOnly
POST   /api/v1/expenses                             201          AdminOnly
PUT    /api/v1/expenses/{id}                        200          AdminOnly
DELETE /api/v1/expenses/{id}                        204          AdminOnly
```

```jsonc
// POST /api/v1/expenses
{ "title": "Office rental", "amountMinor": 50000, "incurredOn": "2026-04-01", "note": null }

// ExpenseResponse
{
  "id": "…",
  "title": "Office rental",
  "amountMinor": 50000,          // piastres
  "currency": "EGP",             // server-controlled
  "incurredOn": "2026-04-01",
  "note": null,
  "createdAtUtc": "…", "updatedAtUtc": "…"
}
```

**There is no category, and none is coming in this phase.** The coach asked to write down "Office
rental — EGP 500", not to keep books. There is also no receipt, no supplier and **no athlete** — an
expense belongs to the coach and names nobody.

| Field | Rule |
|---|---|
| `title` | **Required**, non-blank, trimmed, **max 200** characters |
| `amountMinor` | **Required**, integer piastres, **strictly > 0**, max **1,000,000,000** (ten million EGP) |
| `incurredOn` | **Required**, `YYYY-MM-DD`. The date on the receipt |
| `note` | Optional, **max 1000**. Null and an empty string both clear it and both read back as `null` |

`amountMinor > 0` differs from a package price, where `0` is a real decision (a comped athlete). A
zero-value expense is a typo, and one that got through would quietly distort every summary it
appeared in.

`incurredOn` is **deliberately unbounded** in both directions: entering last year's receipts and
recording a cost already committed for next month are both legitimate.

**`incurredOn` decides which period an expense counts in — not when it was typed.** A receipt
entered late still lands in the month it belongs to.

**`coachId` and `currency` are not in the request and cannot be.** The coach comes from the token;
the currency is server-controlled `EGP`, exactly as every package price is. An unexpected `coachId`
in the body is ignored, not honoured.

#### Listing

`from` and `to` filter on `incurredOn` and are **BOTH INCLUSIVE** — unlike the half-open UTC
windows the session endpoints use. These are dates a person typed: `from=2026-03-01&to=2026-03-31`
means the whole of March **including the 31st**. Either may be sent alone.

Paged in the usual envelope, `page` from 1, `pageSize` 20 by default and capped at 100, clamped
rather than rejected. Ordered by `incurredOn` **DESCENDING** with the id breaking ties. A coach
with no expenses, or none in range, gets an **empty page**, not a 404.

#### PUT is a full replacement

Send `title`, `amountMinor` and `incurredOn` every time, and send `note` every time you intend to
keep it — a field left out is **cleared**, not left alone. The same rule the profile, purchase and
session-note endpoints follow, and the reason this is `PUT` and not `PATCH`. The same validation as
`POST` applies, so an expense cannot be edited into a state it could not have been created in.

#### DELETE is a hard delete

The row is gone and stops counting towards every summary immediately, **including past periods it
used to appear in**. Safe here in a way it would not be for a purchase: an expense is the coach's
own note to themselves, nothing references it, and a mistyped one they could not remove would sit
in their totals forever. The deletion is audited with the amount and date **first**, so what was
removed survives in the log even though the row does not. Deleting twice is `404`, not a silent
success.

#### Answers

| Case | Answer |
|---|---|
| Unknown id, or another coach's | `404 EXPENSE_NOT_FOUND` — indistinguishable |
| Athlete calling any of the four | `403` |
| No token | `401` |
| Invalid field | `400 VALIDATION_FAILED`, naming the field |

### NEW — the finance summary

```
GET /api/v1/finance/summary?period=Weekly|Monthly|Yearly|AllTime   200   AdminOnly
```

```jsonc
{
  "period": "Monthly",
  "timeZone": "Africa/Cairo",
  "fromUtc": "2026-02-28T22:00:00Z",   // null for AllTime
  "toUtc":   "2026-03-31T22:00:00Z",   // null for AllTime
  "currency": "EGP",
  "incomeMinor": 700000,
  "expensesMinor": 560000,
  "netMinor": 140000,                  // SIGNED — may be negative
  "incomeCount": 3,
  "expenseCount": 4,
  "pendingMinor": 500000,              // OUTSTANDING, never income
  "pendingCount": 1
}
```

`period` defaults to **Monthly** and takes the same four values as the dashboard, computed by the
**same code**: Weekly is the current week starting **Monday**, Monthly the current month from the
1st, Yearly the current year from 1 January, AllTime has no bound. Boundaries are the **Admin's own
time zone** converted to UTC, so a late-evening payment falls in the month the coach was working
rather than the one UTC says. The zone used is echoed back and falls back to `UTC` if unrecognised.

#### What counts

| Figure | Source | Dated by |
|---|---|---|
| `incomeMinor` / `incomeCount` | Purchases with `status: "Paid"` | `paidAtUtc` |
| `expensesMinor` / `expenseCount` | Expenses | `incurredOn` |
| `pendingMinor` / `pendingCount` | Purchases with `status: "Pending"` | `createdAtUtc` |

- **A PENDING PURCHASE IS NEVER INCOME.** The money has not arrived. It is reported separately, and
  **`pendingMinor` must never be added to `incomeMinor`** — it is what athletes still owe. It is
  dated by `createdAtUtc` because a pending purchase has no payment date; that is the whole of what
  makes it pending.
- **A zero-price paid purchase counts once and contributes nothing** — `+1` to `incomeCount`, `+0`
  to `incomeMinor`. A comped package is a real transaction that brought in no money.
- **An Admin-recorded sale is income like any other.** It is money the coach took in person, and
  excluding it would make this screen disagree with their bank.
- **`netMinor` is `incomeMinor` minus `expensesMinor`, signed, and legitimately negative** in a
  period the coach spent more than they took. **Do not clamp it.**
- Every amount is an integer count of **piastres**, and `currency` is returned once for the whole
  response rather than on each figure.
- **A period with nothing in it returns zeros, not a 404.**

#### Still separate from Admin Home

`GET /api/v1/dashboard/admin` is delivery statistics and **carries no money**; this is money and
carries no sessions. The two share only their period machinery. **No financial cards were added to
Home in this phase** — a test asserts the dashboard has none.

### Not in this phase, deliberately

Expense categories, receipts and file attachments, refunds and reversals, per-Admin InstaPay,
multi-Admin permissions, notifications, charts or trends, income broken down by athlete or package,
and financial cards on Admin Home.

### Nothing was renamed

`PackagePurchase`, `PackagePurchaseResponse`, `PurchasePaymentStatus`, every `/purchases` route and
`/payments/instapay-instructions` are **unchanged**. "Income" is a derived figure on the new summary
— there is no Income entity and no Income table, because a paid purchase already records the
amount, the currency and the moment it was paid.

---

## Phase 13f — A free package completes itself

**No shape changed. No new field, route or status code.** `POST /api/v1/me/purchases` can now come
back `Paid` instead of `Pending`, using fields the response has always carried.

**The app must branch on `status` here.** If it assumes `Pending` — which was safe until now — a
free package leaves the athlete on a payment screen for a package they already own.

### What was wrong

Every athlete-originated purchase was born `Pending`, whatever it cost. That is right for any
price above zero: the athlete pays by InstaPay and the coach confirms receipt.

A price of **zero** is legitimate — the coach sets a custom price of `0` to comp an athlete, or
prices an option at `0` outright, and both have always been allowed. But a free purchase waited
for an Admin to confirm that no money had arrived, which is not something anybody can confirm. The
athlete sat behind a payment they could not make, and the package their coach had given them never
came into existence.

### What happens now

When the **resolved** price is `0`, the purchase completes at selection: the package is created
and activated in the same call, and the athlete needs nothing from the Admin.

```jsonc
// POST /api/v1/me/purchases  ->  201, an option that resolves to 0
{
  "status": "Paid",                     // NOT Pending
  "priceMinor": 0,
  "purchasedPackageId": "…",            // the package EXISTS — GET /api/v1/packages/{id}
  "paidAtUtc": "2026-09-21T14:02:11Z",
  "paidByUserId": null,                 // nobody confirmed anything
  "origin": "Athlete"                   // unchanged — price does not decide who started it
}
```

- **`purchasedPackageId` is filled in**, and `GET /api/v1/me/package` returns that package on the
  very next call. No Admin action, no refresh, no waiting.
- **`paidByUserId` is `null`.** No Admin confirmed a payment, and the athlete's own id is not
  written there — that would be a claim nobody made. `paidByUserId` was already nullable and
  already null for backfilled purchases. **Read `status` and `purchasedPackageId` to know whether
  a purchase is done; `paidByUserId` says *who*, not *whether*.**
- **`origin` stays `Athlete`.** What a package cost does not change who started buying it.
- **No fake payment is recorded.** There is no transaction, no reference and no amount that did
  not move.

### Nothing else changed

| Case | Behaviour |
|---|---|
| Resolved price **> 0** (default, loyalty or custom) | **Exactly as before** — `Pending`, InstaPay, Admin confirms |
| Resolved price **= 1 piastre** | `Pending`. Only exactly zero is free |
| `POST /purchases/{id}/mark-paid` | Unchanged, and still idempotent |
| Admin-direct sale (`POST /athletes/{id}/packages`) | Unchanged — already immediate, and still names the Admin in `paidByUserId` |
| BR-03, one active package per athlete | **Still enforced.** A free selection while a package is active is `409 ACTIVE_PACKAGE_EXISTS`, and selecting a free package twice is a conflict the second time rather than a second package |

Revising counts too: a pending purchase re-pointed at an option that now resolves to `0` completes
on the spot and comes back `200` with `status: "Paid"` and the same purchase id.

### What the Flutter app needs to do

1. After `POST /api/v1/me/purchases`, **read `status`**.
   - `"Pending"` → the existing flow: show InstaPay instructions, wait for the coach.
   - `"Paid"` → skip payment entirely. The package is active; route to it using
     `purchasedPackageId`, or re-read `GET /api/v1/me/package`.
2. Do not treat `paidByUserId == null` as "not really paid". It is null for every free purchase by
   design.
3. Nothing to regenerate beyond the usual client refresh — no model changed.

The endpoint's `summary` and `description` in `openapi.yaml` were rewritten to say all of this.
That is the only contract diff, and it is documentation: no schema, path, field or status code
moved.

---

## Phase 13e — Package Session History

**Additive. Nothing existing changed.** Two new read endpoints answer "what was this package spent
on?", for the Admin on Athlete Profile and for the athlete on their own Package History.

```
GET /api/v1/packages/{packageId}/sessions?page=1&pageSize=20        200  paged  AdminOnly
GET /api/v1/me/packages/{packageId}/sessions?page=1&pageSize=20     200  paged  AthleteOnly
```

The two are **item for item and field for field the same response**, so one screen serves both.

### `packageId` is the purchased package, never the catalogue entry

This is the likeliest mistake to make, so it is worth saying plainly. There are two ids in play:

| Field | What it is | Use it here? |
|---|---|---|
| `PurchasedPackageResponse.id` | The package **this athlete owns** | **Yes** |
| `PurchasedPackageResponse.packageOptionId` | The **catalogue entry** it was bought from | **No** |

A `packageOptionId` is shared by every athlete who ever bought that option. Passing one returns
`404 PACKAGE_NOT_FOUND` rather than anybody's sessions.

Reach `packageId` from the active-package card (`GET /athletes/{athleteId}/packages/active`, or
`GET /me/package`) or from any row of the history (`GET /athletes/{athleteId}/packages`, or
`GET /me/packages`). Historical packages work exactly as the active one does.

### Only sessions that CONSUMED from the package appear

A session is in the list **exactly when it took one session off that package**. This is the whole
definition, and it is what makes the list trustworthy:

> **`totalCount` equals the package's `usedSessions`.** Always.

| Session | In the list? | Why |
|---|---|---|
| Attended | **Yes** | BR-05 — it consumed one |
| No-show the coach **charged** | **Yes** | The coach chose to deduct it |
| Observation the coach chose **deducts** | **Yes** | BR-07 — it consumed one |
| **Scheduled** | No | BR-04 — a booking deducts nothing |
| **Cancelled** | No | BR-06 — a cancellation deducts nothing |
| No-show the coach did **not** charge | No | It cost the athlete nothing |
| Observation the coach chose does **not** deduct | No | It cost the athlete nothing |

So `status` is always `Attended` or `NoShow`, and never `Scheduled` or `Cancelled`.

**This is not a list of everything that was arranged around a package.** A session the athlete
cancelled is real history and is simply not what this endpoint answers — use
`GET /api/v1/sessions` for that. There is deliberately no flag to include the others: the count
matching `usedSessions` is the property the screen relies on, and an option to break it would
make that guarantee conditional.

### The row

```jsonc
{
  "id": "…",                              // the session → GET /api/v1/sessions/{id}
  "startUtc": "2026-03-02T09:00:00Z",
  "endUtc":   "2026-03-02T10:00:00Z",
  "durationMinutes": 60,
  "deliveryType": "Online",               // Online | FaceToFace | Observation
  "status": "Attended",                   // Attended | NoShow — never anything else
  "locationOrPlatform": "Zoom",           // nullable
  "consumedPackagePosition": 3,           // the N in "Session N" — always present
  "attendedAtUtc": "2026-03-02T10:05:11Z",// null on a no-show
  "hasNotes": true
}
```

- **`consumedPackagePosition`** is one-based and always present — a row without a deduction is not
  in this list at all. It records the order the sessions were **deducted** in, which is the order
  the coach resolved them. That is almost always the order they happened in, but a coach who marks
  Thursday attended before Tuesday gives Thursday the lower position. **Render the row order for
  "Session 1, 2, 3…" and treat this as the recorded position**, or the two can disagree.
- **`attendedAtUtc`** is `null` on a no-show, which did not attend anything.
- **`hasNotes`** says whether there is anything to expand into, so a list renders without a call
  per session. The notes themselves stay at `GET /sessions/{sessionId}/notes` (Admin) and
  `GET /me/notes` (athlete) — a second copy here could disagree with those.

Deliberately absent, on **both** routes: `meetingUrl`, `rescheduleUrl`, `cancelUrl`,
`attendedByUserId`, the Calendly identifiers and `athleteName`. Join links have no business in a
history view, and a screen already scoped to one athlete's package does not need their name.

### Ordering — oldest first

`startUtc` **ASCENDING**, with the id breaking ties so the order is total and a session cannot
appear on two pages.

**This is the opposite of the package history and the notes history**, which are newest first. It
is deliberate: a package reads as the course it was — Session 1, then 2, then 3.

Paged in the usual envelope: `items` plus `page`, `pageSize`, `totalCount`, `totalPages`,
`hasNextPage`, `hasPreviousPage`. `page` starts at 1, `pageSize` defaults to 20 and is capped at
100, and values outside the range are clamped rather than rejected.

### Answers

| Case | Answer |
|---|---|
| Package with deductions | `200`, oldest first, paged |
| Package nothing has been spent from yet | `200` with an **empty page** — not a 404 |
| Closed or completed package | `200` — history is the point |
| Unknown `packageId`, or a `packageOptionId` | `404 PACKAGE_NOT_FOUND` |
| Another coach's package (Admin route) | `404 PACKAGE_NOT_FOUND` — indistinguishable |
| Another athlete's package (`/me` route) | `404 PACKAGE_NOT_FOUND` — indistinguishable |
| Athlete calling the Admin route | `403` |
| Admin calling the `/me` route | `403` |
| Paused athlete | `403 ACCOUNT_PAUSED`, as everywhere |
| No token | `401` |

A foreign package is a **404, not a 403**, on both routes, so a package id cannot be probed for
existence — the same rule every other resource in this API follows.

### Historical accuracy

Editing or archiving the catalogue option a package came from **does not touch this list**. The
package carries its own snapshot of what was bought and nothing here is looked up from the
option, so a package sold a year ago still reads exactly as it was.

---

## Phase 13d — Session note titles, and notes shared with the athlete

**BREAKING for Add/Edit Session Note.** `title` is now required on both write calls. Also: session
notes are no longer private to the coach — the athlete reads their own.

### BREAKING — a note has a required title

```jsonc
// POST and PUT /api/v1/sessions/{sessionId}/notes
// was
{ "content": "Held her line under pressure." }
// now
{ "title": "Composure", "content": "Held her line under pressure." }
```

- **`title`** — required, non-blank, trimmed, **at most 200 characters**. What a history row shows
  first.
- **`content`** — unchanged: required, non-blank, at most 4000.
- **`PUT` replaces both.** There is no patch: sending only one field is `400 VALIDATION_FAILED`,
  not a change to that field alone. The screen edits them together, and no order of two setters
  leaves a note half-changed.
- A missing or blank title is `400 VALIDATION_FAILED` with `Title` in `errors`.

`title` is added to **every** note response: `SessionNoteResponse` (all four per-session routes)
and `AthleteSessionNoteResponse` (both histories).

**Ship the Admin app in step.** The moment this deploys, an app build that does not send `title`
gets `400` on every Add and Edit.

### Existing notes already have titles

The migration backfilled every note that predates this from **its own first line**, cut to 200
characters, falling back to `"Untitled note"` only if that yields nothing. Nothing was invented
from outside the note, and the coach can rewrite any of them like any other title.

### NEW — the athlete reads their own Session Notes History

```
GET /api/v1/me/notes?page=1&pageSize=20     200  paged     AthleteOnly
```

**Item for item and field for field the same response** as the Admin's
`GET /api/v1/athletes/{athleteId}/notes`, so the two screens share one model.

Always the caller's own: there is **no athlete id** in the route or the body, so there is nothing
to authorise beyond being signed in as an athlete, and one athlete can never read another's notes.

| Case | Answer |
|---|---|
| Athlete with notes | `200`, newest first, paged |
| Athlete with no notes, or no completed profile | `200` with an **empty page** — not a 404 |
| Admin calling it | `403` — it is athlete-only, like every other `/me` route |
| Paused athlete | `403 ACCOUNT_PAUSED`, as everywhere |
| No token | `401` |

### Session notes are now shared — read this

Notes were Admin-only when they were introduced. **They are not any more.** The athlete sees
everything their coach has written about their sessions, and there is **no cutoff**: notes written
before this decision are visible too.

There is deliberately **no private note, no visibility flag and no per-note toggle**. A coach
writing a note should assume the athlete will read it.

**Read-only for the athlete.** There is no `POST`, `PUT` or `DELETE` under `/me/notes`, and the
per-session write routes stay Admin-only and answer `403` to an athlete. Notes are written on
Session Details and nowhere else.

`GET /api/v1/sessions/{sessionId}/notes` **stays Admin-only** — it is the coach's working view of
one session, and it is not the route that was opened up.

### Unchanged

- **Many notes per session.** No unique constraint on the session, no relationship change. The UX
  may normally produce one note per session; the backend still stores as many as it is given.
- `createdAtUtc` still does not move when a note is edited; `updatedAtUtc` still does. Both
  histories are still ordered `createdAtUtc DESC` with the id breaking ties.
- `GET /api/v1/athletes/{athleteId}/notes` is exactly as Phase 13c shipped it, plus `title`.
- All delivery types still appear together, and there is still no `isObservation`.
- **Still no attachments** — no `attachments` field, not even an empty one. That is a later slice
  on shared Files infrastructure.

### Migration

`AddSessionNoteTitle` — adds the column nullable, backfills from each note's own first line, then
makes it required. Three steps rather than one because the table already has rows: added
`NOT NULL DEFAULT ''` in a single step, as the scaffolder proposed, every existing note would have
been given an empty title, which the validator rejects — so the coach could not have edited such a
note without first inventing a title for it. Verified against real rows, including a multi-line
note, which took its first line.

### For the app

1. **Admin:** add a title field to Add/Edit Session Note. Both fields required; send both on edit.
2. **Admin:** show `title` in the per-session list and in the Session Notes History.
3. **Athlete:** new screen reading `GET /api/v1/me/notes` — the same model as the Admin history.
   Read-only; no add, edit or delete affordance.
4. Empty `items` is the empty state; there is no 404 for an athlete with no notes.
5. Nothing else about notes changes.

---

## Phase 13c — Session Notes History

**Purely additive.** One new read endpoint, no migration, no schema change, and **nothing about
the existing session-note endpoints moves**. Add, edit, list-per-session and delete behave exactly
as they did, including `createdAtUtc` staying frozen when a note is edited.

The Admin can now open an athlete and see **every session note for that athlete in one place**,
newest first, instead of opening each session in turn.

### NEW — an athlete's Session Notes History (Admin only)

```
GET /api/v1/athletes/{athleteId}/notes?page=1&pageSize=20     200  paged
```

`athleteId` is the athlete's **USER** id, matching every other `/athletes/{athleteId}` route.

```jsonc
{
  "items": [
    {
      "id": "…",                                  // the note
      "sessionId": "…",                           // the session it belongs to
      "content": "Worked on pre-race routine.",
      "authorUserId": "…",
      "createdAtUtc": "2026-09-14T11:02:00Z",
      "updatedAtUtc": "2026-09-14T11:02:00Z",
      "sessionStartUtc": "2026-09-14T09:00:00Z",  // the session, inlined
      "sessionEndUtc":   "2026-09-14T10:00:00Z",
      "sessionDeliveryType": "Observation",       // Online | FaceToFace | Observation
      "sessionStatus": "Attended",                // Scheduled | Attended | Cancelled | NoShow
      "sessionLocationOrPlatform": "Cairo International Stadium"
    }
  ],
  "page": 1, "pageSize": 20, "totalCount": 37,
  "totalPages": 2, "hasNextPage": true, "hasPreviousPage": false
}
```

### These are the same notes, not a second system

Every row here was written by `POST` or `PUT /api/v1/sessions/{sessionId}/notes`. There is no
separate notes entity, no copy, and nothing to keep in step: editing a note through the per-session
endpoint changes what this returns, and deleting one removes it from here. This endpoint is
**read-only** — notes are still written on Session Details and nowhere else.

### All delivery types, one list

`Online`, `FaceToFace` and `Observation` notes appear **together**, ordered as one history.

**An observation is simply one `sessionDeliveryType`.** There is no separate observation history
and **no `isObservation` field** — it would be `sessionDeliveryType` compared to one value, and a
second copy of one fact is how two fields end up disagreeing. If the screen marks observations,
compare `sessionDeliveryType` to `"Observation"`.

### Ordering

`createdAtUtc` **descending**, with the note `id` breaking ties so the order is total and a note
cannot appear on two pages or be skipped between them.

`createdAtUtc` **does not move when a note is edited** — this is existing behaviour and the reason
the history stays stable: correcting a note written last week does not jump it to the top.
`updatedAtUtc` is what shows it was edited, and the app can render "edited" by comparing the two.

### Why the session fields are inlined

Each row carries its session, so the screen renders a page **without a second call per session**.

It is deliberately **not** a nested `SessionResponse`: that model carries `athleteName`, which is
redundant on a screen already scoped to one athlete, and `meetingUrl` / `rescheduleUrl`, which are
join links that would invite the app to offer "join" against a session that finished months ago.

`sessionId` is on every row and is what links a note back to Session Details —
`GET /api/v1/sessions/{sessionId}`. **No note-details endpoint exists or is needed**; everything
about a note is already in the row.

### Paging

The usual envelope: `items`, `page`, `pageSize`, `totalCount`, `totalPages`, `hasNextPage`,
`hasPreviousPage`. `page` starts at 1, `pageSize` defaults to 20 and is capped at 100. Values
outside the range are **clamped, not rejected** — `page=0` reads as 1, `pageSize=5000` as 100.

Page until `hasNextPage` is false rather than until a short page.

### Errors and access

| Case | Answer |
|---|---|
| Athlete not found, or belongs to another coach | `404 ATHLETE_NOT_FOUND` |
| Athlete exists, has no notes | `200` with an **empty page** — a real answer, not an error |
| Caller is an athlete | `403` |
| No token | `401` |

Admin only, as the per-session note endpoints already are. **Session notes remain invisible to
athletes**; nothing in this change exposes them. The coach identity comes from the token and never
from the route, so another coach's athlete is a `404` rather than a `403` — an id must not be
probed for existence.

### No image attachments

Notes carry **no attachments**, and there is deliberately no `attachments` field on this response
— not even an empty placeholder. Image support will be designed separately on shared Files
infrastructure, and adding it later is an additive change.

### For the app

1. One `SessionNote` model for this screen, flat, with the `session*` fields inlined.
2. Call `GET /api/v1/athletes/{athleteId}/notes` from the Athlete Profile with the same athlete id
   the profile screen already holds.
3. Render newest first; page until `hasNextPage` is false.
4. Use `sessionDeliveryType` to label the row, and `sessionId` to navigate to Session Details.
5. `404 ATHLETE_NOT_FOUND` is a real error; an empty `items` array is the empty state.
6. Nothing about Session Details or its Add/Edit note behaviour changes.

---

## Phase 13b — Recognised package features, and Observation eligibility

**BREAKING for the package screens.** `features` changes shape everywhere it appears, and the
athlete may no longer file an Observation Request unless their active package includes the
Observations feature. Nothing else moves: no endpoint is added or removed, and the Observation
Request flow itself — Pending, revise, cancel, adjust, accept, decline — is exactly as Phase 13
shipped it.

A package feature used to be a line of text and nothing else, so there was no way to say "this
package lets the athlete ask to be observed" except by reading the text — which the coach is free
to reword, translate, or capitalise differently. A feature now carries an optional **code**: a
stable name the backend acts on, beside the text the athlete reads.

### The feature model

```jsonc
// was
"features": ["Weekly video call", "Observations"]

// now
"features": [
  { "text": "Weekly video call", "code": null },
  { "text": "Coach attends your competitions", "code": "Observations" }
]
```

- **`text`** — required, non-blank, at most 100 characters, free-form in any language. What the
  athlete reads. **Never** used to decide anything.
- **`code`** — `null` or omitted for an **ordinary feature**, which is what nearly every feature
  is and exactly what a feature was before this change. Arbitrary text, up to ten of them,
  repeated wording allowed, no restrictions of any kind. The Admin goes on adding whatever they
  like.
- A non-null `code` names a feature the backend acts on. **`Observations` is the only one so far.**
  Treat the field as an **open enum**: more will be added, and a client that throws on an unknown
  value breaks on a backend deployment.
- **At most one feature per option may carry a given code** — `400 VALIDATION_FAILED` on `features`
  otherwise. Ordinary features are unaffected by that rule.
- An unrecognised code is refused with `400`, rather than stored and silently doing nothing.

The order of the list is still meaning — it is what the athlete reads down the card — and the order
sent is the order stored and returned.

### Where `features` changed shape

Requests (Admin):

```
POST /api/v1/package-options
PUT  /api/v1/package-options/{id}
```

Responses — `PackageOptionResponse`:

```
GET  /api/v1/package-options
GET  /api/v1/package-options/{id}
POST /api/v1/package-options                    201
PUT  /api/v1/package-options/{id}
POST /api/v1/package-options/{id}/archive
POST /api/v1/package-options/{id}/restore
```

Responses — `CatalogueItemResponse`:

```
GET  /api/v1/catalogue                          the athlete's own catalogue
GET  /api/v1/athletes/{athleteId}/catalogue      the Admin's preview of it
```

Responses — `PackagePurchaseResponse`:

```
POST /api/v1/me/purchases                       201 selected, 200 revised
GET  /api/v1/me/purchases/current
GET  /api/v1/purchases                          items
GET  /api/v1/purchases/{id}
POST /api/v1/purchases/{id}/mark-paid           the nested purchase
```

`AthletePricingItem` (`GET /api/v1/athletes/{athleteId}/pricing`) carries no features and is
unchanged.

### NEW — `includedFeatures` on a purchased package

`PurchasedPackageResponse` gains one field:

```jsonc
"includedFeatures": ["Observations"]   // array of codes, OFTEN EMPTY
```

The recognised features the package **grants**, snapshotted at purchase. There is deliberately no
display text here — the feature lines the athlete read are on the purchase, and a second copy of
them could disagree with it.

It appears on every endpoint that returns a purchased package:

```
GET  /api/v1/me/package
GET  /api/v1/me/packages                        items
GET  /api/v1/athletes/{athleteId}/packages/active
GET  /api/v1/athletes/{athleteId}/packages       items
POST /api/v1/athletes/{athleteId}/packages       201
GET  /api/v1/packages/{id}
POST /api/v1/packages/{id}/close
POST /api/v1/purchases/{id}/mark-paid            the nested package
POST /api/v1/sessions/{id}/attend                the nested package, nullable
```

**Expect `[]` on every package that already exists**, active ones included. That is correct rather
than lossy: no catalogue option could carry a code before this change, so nothing was ever sold
with one. An athlete on a package bought last month becomes eligible when the coach sells them a
new one that includes the feature.

### The snapshot, and why it is the authority

`includedFeatures` is **frozen at purchase** and is the only thing any eligibility rule reads.

- Editing the catalogue option afterwards changes nothing about a package somebody bought — adding
  Observations to the template does not hand it to them, and removing it does not take it away.
- Confirming a payment builds the package from the **purchase snapshot**, so an option edited
  between selecting and confirming cannot change what the athlete receives. Revising a pending
  selection re-snapshots it, as it already did for the name, session count and price.
- The display text of a feature is never consulted. A package whose line reads `"Observations"`
  with `code: null` grants **nothing**; a package whose line reads `"I come and watch you compete"`
  with `code: "Observations"` grants it.

### NEW error — `OBSERVATIONS_NOT_INCLUDED`, HTTP 403

```
POST /api/v1/me/observation-requests             403 OBSERVATIONS_NOT_INCLUDED
```

Returned when the athlete has **no active package**, or their active package's `includedFeatures`
does not contain `Observations`. **One code for both cases**: the athlete's next step is the same
either way, and two codes for one condition is how a client ends up handling only one of them.

`403` rather than `409` — nothing conflicts, there is no version to re-read that would make it
succeed, and the athlete is simply not permitted this action. It is **not** a role or sign-in
failure: the caller is a perfectly valid athlete, and the app must not treat it as an auth problem.

Read `includedFeatures` from `GET /api/v1/me/package` to show or hide **Request an Observation**.
That is UX; this endpoint enforces the rule whatever the app drew.

### What the rule deliberately does NOT touch

| Endpoint | Behaviour |
|---|---|
| `POST /api/v1/sessions/observations` | **Unchanged.** The Admin recording an observation directly needs no package and no feature (A-03). The coach decides what the coach observes. |
| `POST /api/v1/observation-requests/{id}/accept` | **Unchanged.** No package required, and no feature check. The coach agreed to be somewhere; a package that lapsed in between is not a reason to withdraw that. |
| `PUT /api/v1/me/observation-requests/{id}` | **Unchanged.** A Pending request stays the athlete's to edit even after eligibility lapses — they may still need to correct the venue. |
| `POST /api/v1/me/observation-requests/{id}/cancel` | **Unchanged.** Always theirs to withdraw. |
| `GET` on any observation request | **Unchanged.** Reading is never gated. |

Asking is still free of charge in sessions: nothing is deducted by filing a request or by accepting
one, and the balance still moves only at Mark as Attended (BR-04, BR-07).

### One migration

`AddRecognisedPackageFeatures`:

- `PackageOptionFeatures.Code`, nullable, with a filtered unique index per option. Every existing
  row keeps a null code and is correct as it stands.
- `PurchasedPackages.IncludedFeatures`, an array of codes, empty for every existing package.
- `PackagePurchases.Features` moves from an array column to a `PackagePurchaseFeatures` child
  table, because a feature is now two values. **Existing snapshots are copied across, in order,
  before the old column is dropped** — including the empty ones belonging to packages that predate
  Phase 8.

### For the app

1. One `PackageFeature { text, code }` model, used by package options, the catalogue and purchases.
2. Parse `code` leniently — unknown values must not throw.
3. A feature editor that lets the Admin add ordinary features exactly as before, plus a way to mark
   one as Observations. Unlimited ordinary features; at most one of each code.
4. Show or hide **Request an Observation** from `includedFeatures` on `GET /me/package`, and handle
   `403 OBSERVATIONS_NOT_INCLUDED` as a message rather than an error state.
5. Nothing on the Admin's own observation screens changes.

---

## Phase 13 — Observation Requests

**Additive for every existing caller.** No shape any client already reads has changed, and
nothing about `POST /sessions/observations` moves: the Admin's own way of recording an
observation is untouched and still there. One new table, one migration, nine new endpoints.

The athlete asks their coach to come and watch them — a competition, a training session — and the
coach answers. Until now an observation could only start with the Admin (**A-03**); this is the
second way one comes to exist, and both end in the same place: a `Session` with
`deliveryType: Observation`, after which attendance, notes, cancellation and package progress are
the behaviour that session already has.

```
athlete creates → Pending → athlete edits or cancels   → Cancelled
                          → Admin adjusts, still Pending
                          → Admin declines             → Declined
                          → Admin accepts              → Accepted + a real Session
```

### A request is not a session

Nothing appears on any schedule and nothing can be attended until the Admin accepts. A Pending
request is **not** returned by `GET /sessions`, `GET /sessions/upcoming`, or the dashboard's
`todaySessions` — those are sessions, and a request is not one yet. The app draws the athlete's
pending asks from `GET /me/observation-requests` and the coach's queue from
`GET /observation-requests?status=Pending`.

### NEW — the athlete's own requests (Athlete only)

```
POST   /api/v1/me/observation-requests             201
GET    /api/v1/me/observation-requests             200  paged
GET    /api/v1/me/observation-requests/{id}        200
PUT    /api/v1/me/observation-requests/{id}        200  Pending only
POST   /api/v1/me/observation-requests/{id}/cancel 200  Pending only
```

Always the caller's own. **There is no athlete id** in any of these routes or bodies, so there is
nothing to authorise beyond being signed in as an athlete, and a request cannot be filed against
or read from anyone else. Another athlete's request is `404 OBSERVATION_REQUEST_NOT_FOUND`, never
403 — an id must not be probed for existence.

```jsonc
// POST, and the same body for PUT
{
  "requestedStartUtc": "2026-10-04T10:00:00Z",    // UTC, and in the FUTURE
  "location": "Cairo International Stadium",      // REQUIRED
  "details": "National final — watch my starts.", // optional
  "requestedDurationMinutes": 90                  // optional, defaults to 60
}
```

- **`location` is required.** An athlete asking to be observed is asking their coach to come
  somewhere, and where is the whole question. This differs from the Admin's own
  `POST /sessions/observations`, where it is optional.
- **`details` is optional.** Nothing to say to the coach is a normal thing to have. Null and `""`
  both clear it and both read back as `null`.
- **`requestedDurationMinutes` defaults to 60.** The athlete's form collects a date, a time, a
  place and some context — not a duration — so the request carries a proposal the Admin can
  change rather than an absent one that cannot be drawn as a block. 15 to 1440 when sent.
- **`requestedStartUtc` must be in the future**, unlike `POST /sessions/observations`, which
  deliberately permits a past date: the Admin records what happened, the athlete asks for what
  has not.
- **An athlete may have several pending requests at once.** Two competitions are two things to
  ask for. Deliberately unlike a package purchase, where only one may be pending and a second
  selection revises the first.
- **No package is required to ask, and none is consumed by asking.**

`PUT` is a **full replacement, not a patch**, like the profile and purchase endpoints: send every
field every time. **Omitting `details` clears it**, and omitting `requestedDurationMinutes`
returns the request to 60.

### NEW — the Admin's queue (Admin only)

```
GET    /api/v1/observation-requests               200  paged, ?status= &athleteId=
GET    /api/v1/observation-requests/{id}          200
PUT    /api/v1/observation-requests/{id}          200  adjust, still Pending
POST   /api/v1/observation-requests/{id}/accept   200  → creates the Session
POST   /api/v1/observation-requests/{id}/decline  200  → no Session, ever
```

Paged in the same envelope as every other list here — `items` plus `page`, `pageSize`,
`totalCount`, `totalPages`, `hasNextPage`, `hasPreviousPage`; `page` from 1, `pageSize` 20 by
default and capped at 100, clamped rather than rejected. `athleteId` is the athlete's **user** id,
matching every other `/athletes/{athleteId}` route; an unknown one is `404 ATHLETE_NOT_FOUND`
rather than an empty page, because an empty page is a real answer here.

**Ordered soonest first** by `requestedStartUtc`, id breaking ties. A review queue is a list of
things about to happen, and the one the coach has least time to answer belongs at the top. Note
this differs from the purchase and package lists, which are newest first.

Every row carries `athleteName` and `athleteUserId`, so the queue needs no second call to label
itself — the same reason `SessionResponse` carries `athleteName`. The name falls back to the email
address for an athlete who has not completed their profile.

### The response

```jsonc
{
  "id": "…",
  "athleteProfileId": "…",   // what sessions and packages are keyed by
  "athleteUserId": "…",      // what GET /athletes/{athleteId} takes
  "athleteName": "Alex Thompson",
  "requestedStartUtc": "2026-10-04T10:00:00Z",
  "requestedEndUtc": "2026-10-04T11:30:00Z",   // start + duration, so the app never adds it
  "requestedDurationMinutes": 90,
  "location": "Cairo International Stadium",
  "details": "National final — watch my starts.",
  "status": "Pending",       // Pending | Accepted | Declined | Cancelled
  "sessionId": null,         // non-null EXACTLY when status is Accepted
  "createdAtUtc": "…",
  "updatedAtUtc": "…",
  "resolvedAtUtc": null      // null while Pending, non-null on all three terminal states
}
```

### Accepting

`deductSession` is **required** and is the only field with no fallback:

```jsonc
{
  "deductSession": true,          // REQUIRED — BR-07, the Admin's explicit choice
  "requestedStartUtc": "…",       // optional override
  "location": "…",                // optional override
  "details": "…",                 // optional override
  "requestedDurationMinutes": 120 // optional override
}
```

Whether attending the observation will consume a package session is the Admin's decision to make
(BR-07), and an athlete never had it to inherit — which is why it is not on the request and must
be answered here. There is no default, exactly as on `POST /sessions/observations`: an omitted
field and an explicit null are both rejected rather than silently becoming `false`.

**Nothing is deducted by accepting.** The session is created `Scheduled`, a booking never deducts
(BR-04), and the choice is stored as `observationDeductsSession` and applied at Mark as Attended.
**No active package is required to accept**, matching `POST /sessions/observations` — the balance
is only checked when attendance is recorded.

Everything else is an **override**: send a field to change what the athlete asked for, omit it to
accept as requested. Whatever is accepted is **written back onto the request**, so the request
records what was agreed rather than what was originally proposed, and the athlete reading it back
sees the same observation the coach put on the schedule.

The response carries both halves, written in one transaction:

```jsonc
{ "request": { "…": "…", "status": "Accepted", "sessionId": "…" }, "session": { "…": "…" } }
```

**Deliberately no future-date rule on accept.** A request that waited in the queue until its date
passed may still be accepted — that is the past-dated observation `POST /sessions/observations`
already permits.

### Repeating an accept is a conflict, not an idempotent success

`409 OBSERVATION_REQUEST_NOT_PENDING`, and **never a second session**. Three things hold that: a
`SELECT … FOR UPDATE` row lock, so a concurrent repeat waits and then reads a row that is already
Accepted; the Pending guard on the entity; and the `xmin` row version behind both.

**This is stricter than `POST /purchases/{id}/mark-paid`**, which answers a repeat with the
package it already made and `alreadyPaid: true`. An accept that timed out must **re-read the
request** to find its `sessionId` rather than being retried.

### Once it leaves Pending

Accepted, Declined and Cancelled are all **terminal and read-only**. Edit, cancel, accept and
decline are all `409 OBSERVATION_REQUEST_NOT_PENDING` — one code for one condition, rather than
four codes a client would have to handle separately.

After an acceptance, **the date and time belong to the session, not the request.** Change them
through the ordinary session behaviour and cancel through `POST /sessions/{id}/cancel`; the
request keeps the record of what was agreed. An athlete cannot cancel a request the coach has
already accepted — by then there is a real session, and that has its own cancel.

Declined and Cancelled produce **no session, now or ever**. The athlete files a new request if
they want to propose another time.

### New error codes

| Code | Status | When |
|---|---|---|
| `OBSERVATION_REQUEST_NOT_FOUND` | 404 | Unknown id, another athlete's, or another coach's |
| `OBSERVATION_REQUEST_NOT_PENDING` | 409 | Any edit, cancel, accept or decline on a request that has already been answered |

Date, length and required-field rules are ordinary `VALIDATION_FAILED` 400s, as on
`POST /sessions/observations`.

### Calendly is not involved

Observations are arranged in person and never appear on a booking page (**A-03**), so accepting
creates a **purely local** session: no `meetingUrl`, no `rescheduleUrl`, no Calendly event, and
nothing sent to or read from Calendly at any point in this flow. Cancelling that session later
takes the branch in `SchedulingService.CancelAsync` that skips Calendly because there is no event
to cancel.

### Not implemented, deliberately

- **No decline reason.** The coach declining is not asked to explain in a column; if they need to,
  that is a conversation. Add one only if the client asks.
- **No notifications.** Nothing tells the coach a request has arrived or the athlete that it was
  answered — `Modules.Notifications` does not exist yet. Both apps discover the change by reading.
  This is the most visible gap in the flow and should be revisited when notifications land.
- **No attachments.** Out of scope with the rest of file storage.

### Supersedes a closed decision

**A-03 said observations are created manually by the Admin, and only that.** That is still true of
`POST /sessions/observations`, which is unchanged — but it is no longer the whole story, and
`software-architecture.md` A-03, C-02 and `CLAUDE.md` §9 all still describe the narrower rule.
This flow appears in none of the four source documents; it was specified directly by the client.

---

## Phase 12 — Athlete Profile

**Additive for every existing caller**, with one nullability change to a response the mobile app
has not shipped against yet. **No migration**: every column here already existed.

The athlete's own Profile screen — avatar, name, sport, email, phone, Edit Profile, Package
History, Change Password, Log Out. Three of those needed backend work; the rest already existed
and are reused rather than rebuilt.

### NEW — `GET /api/v1/athletes/me/profile` (Athlete only)

The read behind the Profile screen. There was no athlete-facing profile read at all before this:
`/auth/me` answers "who is signed in and where do I route them" and deliberately carries no
contact details, and `/auth/me/profile` is **Admin only** and returns 403 to an athlete.

```jsonc
{
  "userId": "…",
  "fullName": "Alex Thompson",   // null until Complete Profile is finished
  "email": "alex@…",             // READ-ONLY, see below
  "phone": "+20 100 123 4567",   // null until the athlete gives one
  "dateOfBirth": "2001-04-17",
  "gender": "Male",
  "sport": "Tennis",
  "profileCompleted": true
}
```

- Always the caller's own. **There is no athlete id** in the route or the body, so there is
  nothing to authorise beyond being signed in as an athlete.
- An athlete who registered and never finished Complete Profile reads back with `fullName`,
  `dateOfBirth`, `gender`, `sport` and `phone` **all null** and `profileCompleted: false`. That
  is the state, not an error, and not a 404.
- Once `profileCompleted` is true, `fullName`, `dateOfBirth`, `gender` and `sport` are all
  non-null. **`phone` stays optional** and may be null on a complete profile.
- **No avatar field.** See "Not implemented, deliberately".

### `POST /api/v1/athletes/me/profile` gains `phone`

```diff
  {
    "fullName": "Alex Thompson",
    "dateOfBirth": "2001-04-17",
    "gender": "Male",
    "sport": "Tennis",
+   "phone": "+20 100 123 4567"   // optional; null or "" clears it
  }
```

One endpoint still serves **both** Complete Profile and Edit Profile — they set the same fields,
and a second edit endpoint could only drift from this one. The Athlete Profile's *Edit Profile*
posts here.

- **Still a full replacement, not a patch.** Send every field every time. **Omitting `phone`
  clears it** — that is the same rule the other fields have always followed, and it is now
  load-bearing because there is something to lose.
- `phone` is optional: send `null` or `""` to clear it, and it reads back as `null` either way.
  Digits and `+ ( ) - . ` only, up to 40 characters — **the same rule the Admin's
  `PUT /auth/me/profile` applies**, from one shared definition, so the two cannot disagree about
  a number they both write to the same column.
- The response carries `phone` **as stored, after trimming**, so render that field from the
  response rather than from what was sent.

### CHANGED — `AthleteProfileResponse.fullName` is now nullable

```diff
- "fullName": "string"          // required, non-null
+ "fullName": "string | null"   // null before Complete Profile is finished
```

The only breaking-shaped change here, and it exists because the response now serves a **read** as
well as a write. The POST could promise a name because it had just been given one; the GET cannot,
because an athlete may not have one yet. It matches `fullName` on `/auth/me` and on
`AthleteDetail`, which have always been nullable for exactly this reason. The invariant is
unchanged: **`profileCompleted: true` still implies a non-null `fullName`.**

### NEW — `GET /api/v1/me/packages` (Athlete only)

The athlete's **Package History**, paged.

```
GET /api/v1/me/packages?page=1&pageSize=20
```

**Identical to `GET /api/v1/athletes/{athleteId}/packages` item for item and field for field** —
same envelope, same ordering, same paging, same `PurchasedPackageResponse`. One shared query
serves both, so the Admin and athlete Package History screens can be **one screen in the app**,
and the two cannot drift apart.

- Always the caller's own. There is no athlete id, so there is nothing to point at anyone else.
- An athlete who has never had a package gets an **empty page**, not a 404. This differs from
  `GET /api/v1/me/package`, which is the single **active** package and is `404 PACKAGE_NOT_FOUND`
  when there is none — history has nothing to be missing.
- `Active`, `Completed` and `Closed` together, newest first, id breaking ties.
- `page` from 1; `pageSize` defaults 20, capped 100; out-of-range is clamped, not rejected.

### Reused unchanged — Change Password and Log Out

Both are already **role-independent** and need no athlete-specific work:

- `POST /api/v1/auth/change-password`
- `POST /api/v1/auth/logout`

Neither carries a role policy; both sit under the deny-by-default `RequireAuthenticatedUser`
fallback. Two things the Athlete Profile screen must handle that the Admin one never had to:

- **A Google-only athlete has no password.** Change Password returns `400 PASSWORD_NOT_SET` for
  them. Admins are always created with a password, so this path only ever appears for athletes.
  They set a first password through Forgot Password. **This behaviour is unchanged and
  deliberate.**
- **Change Password signs this device out.** Every refresh token is revoked, including the one
  the app is holding. On `200` the app must clear its tokens and route to Login.

### Email is read-only, and stays that way

Returned by the GET so the screen can show it; **not accepted** by the POST, and an `email` sent
in the body is ignored rather than honoured. The address is the login identity, the unique key on
`Users`, and what Google sign-in matches on, so changing it means proving ownership of the new
address and re-issuing tokens. **There is no verification flow, so there is no email change** —
it is a feature of its own, not a field on a form. The Admin profile has said the same since
phase 10; this makes the two consistent.

### Resolved — `phone` is no longer always null

The phase 2 gap "**`phone` is always null**" is **closed**. `AthleteDetail.phone`, on the Admin's
`GET /api/v1/athletes/{athleteId}`, now carries whatever the athlete set on their own Edit
Profile screen. It is still **optional**, so null remains common and means "not given" rather
than "cannot be given" — but a screen must render what is stored instead of assuming it is empty.

There is still **no Admin endpoint to edit an athlete's personal details** — that remains
deferred by the client. The athlete edits their own, which means what the coach reads can now
change underneath them.

### Not implemented, deliberately

**Profile photo.** There is no avatar field in any request or response, and no upload endpoint.
It needs file storage, a multipart upload, a URL column and unauthenticated public serving — an
image tag cannot carry a bearer token, which the InstaPay QR code already had to work around.
That is a phase of its own and was explicitly left out of this one. **The app shows initials.**

---

## Phase 11 — Admin Athlete Profile: pricing view, profile id, paged history

**One breaking change** — `GET /api/v1/athletes/{athleteId}/packages` now returns a page. One new
endpoint, one added field. **No migration**: every value here already existed, and nothing about
how pricing is decided has changed.

### NEW — `GET /api/v1/athletes/{athleteId}/pricing` (Admin only)

The Athlete Pricing screen in one call. It replaces combining `/package-options`,
`/custom-prices` and `/catalogue` and inferring the rest on the client — which would have meant
**reproducing the pricing precedence in the app**, the one thing the pricing design forbids.

```jsonc
{
  "athleteUserId": "…",
  "isLoyal": true,
  "loyaltyDiscountPercent": 15,      // null when the athlete is not loyal
  "currency": "EGP",
  "items": [
    {
      "packageOptionId": "…",
      "name": "Premium 8",
      "sessions": 8,
      "defaultPriceMinor": 400000,   // the list price
      "effectivePriceMinor": 250000, // what THIS athlete pays
      "pricingSource": "Custom"      // "Default" | "Loyalty" | "Custom"
    }
  ]
}
```

**Precedence, decided server-side and never on the client:**

1. A **custom override** wins outright.
2. Otherwise **loyalty** −15%, rounded to the nearest tenth of a pound.
3. Otherwise the **default** price.

They **do not compound.** A loyal athlete with an override pays the override exactly,
undiscounted — an override is an agreed price, not a starting point. `effectivePriceMinor` and
`pricingSource` come from a single server-side decision, so they can never disagree about which
rule applied.

- **`pricingSource` is what drives the row's action.** `Custom` means an override exists and
  *Remove Custom Price* applies; `Default` and `Loyalty` mean there is none to remove. An
  override that happens to equal the default still reports `Custom` — the number is
  indistinguishable, the state is not.
- `loyaltyDiscountPercent` is **null when `isLoyal` is false** — there is no percentage to state,
  and a number there would invite the screen to show "−15%" to someone who does not get it. It
  describes only rows whose source is `Loyalty`.
- **Active options only**, ordered by name to match `GET /package-options`. Archived options
  cannot be sold, so pricing them would price something nobody can buy.
- An empty `items` means the coach has no active options; an unknown athlete is
  `404 ATHLETE_NOT_FOUND`.
- Prices are integer piastres. Divide by 100 to display.

`effectivePriceMinor` is guaranteed equal to the price the athlete sees in their own catalogue —
asserted by a test that reads both.

**Setting and removing overrides is unchanged:**
`PUT`/`DELETE /api/v1/athletes/{athleteId}/custom-prices/{packageOptionId}`, and
`PUT /api/v1/athletes/{athleteId}/loyalty`.

### `GET /api/v1/athletes/{athleteId}` gains `athleteProfileId`

```diff
  {
    "id": "…",                    // the athlete's USER id — what this route takes
+   "athleteProfileId": "…",      // the PROFILE id — what sessions and packages are keyed by
    "fullName": "…", "email": "…", "phone": null,
    "dateOfBirth": "…", "gender": "…", "sport": "…",
    "isLoyal": false, "status": "Active", "profileCompleted": true, "createdAtUtc": "…"
  }
```

Purely additive. The two ids are **not interchangeable**: `athleteProfileId` is what
`POST /api/v1/sessions/observations` wants in its body. `AthleteListItem` already carried it; the
detail did not, so a profile opened without going through the list — a deep link, a notification,
a restored tab — had to fetch a list it never came from to learn the other half. Never null.

### BREAKING — `GET /api/v1/athletes/{athleteId}/packages` returns a page

```diff
- [ { …package… }, { …package… } ]
+ {
+   "items": [ { …package… } ],
+   "page": 1, "pageSize": 20, "totalCount": 7, "totalPages": 1,
+   "hasNextPage": false, "hasPreviousPage": false
+ }
```

The third and last list to move to this envelope, after `/athletes` and `/purchases` — the app
now has **one** paging shape everywhere. The list was previously unbounded: every package the
athlete had ever had, on every profile open.

```
GET /api/v1/athletes/{athleteId}/packages?page=1&pageSize=20
```

- `page` from 1; `pageSize` defaults 20, capped 100; **out-of-range is clamped, not rejected**.
- Ordered **newest first** by `createdAtUtc`, with the id breaking ties so the order is total and
  a package cannot land on two pages.
- `Active`, `Completed` and `Closed` still returned together — unchanged.
- An athlete with no packages gets an **empty page**; an unknown athlete still
  `404 ATHLETE_NOT_FOUND`.

**Reading the profile's two package cards from this one call:** at most one package is `Active`
(BR-03) and it is always the newest, so it sorts first when it exists. The **most recent previous
package** is therefore the first item whose `status` is not `Active`. **Page 1 is enough for both
cards**; *View All* pages on from there.

### Not implemented, deliberately

No payment status on active packages — every active package is Paid by construction, since one
can only be created by `mark-paid` or by an Admin sale born Paid, so the field could only ever
say one thing. No chat, no athlete-level notes, no Admin editing of athlete personal information,
and no new payment endpoint: the Athlete Profile confirms payment with the existing
`POST /api/v1/purchases/{id}/mark-paid`.

---

## Phase 10b — Purchases carry the athlete, and the list is paged

**One breaking change**, and it is the shape of `GET /api/v1/purchases`. Everything else is
additive. No migration.

### BREAKING — `GET /api/v1/purchases` returns a page, not an array

```diff
- [ { …purchase… }, { …purchase… } ]
+ {
+   "items": [ { …purchase… } ],
+   "page": 1, "pageSize": 20, "totalCount": 37, "totalPages": 2,
+   "hasNextPage": true, "hasPreviousPage": false
+ }
```

The same envelope `GET /api/v1/athletes` already uses, so the app has one paging shape, not two.
The list was previously unbounded — every purchase the coach had ever taken, on every load.

```
GET /api/v1/purchases?status=Pending&athleteId=<userId>&page=1&pageSize=20
```

- `status` and `athleteId` are **unchanged**, and still mean exactly what they did.
- `page` starts at 1, `pageSize` defaults to 20 and is capped at 100. **Out-of-range values are
  clamped, not rejected** — `pageSize=5000` gives 100 and a `200`, matching `/athletes`.
- **Filters apply before paging**, so `totalCount` is the number of purchases matching the
  filter, not the number that exist.
- Ordered newest first, with the id breaking ties on `createdAtUtc`. The tiebreak makes the order
  total: without it two purchases created in the same millisecond could swap places between
  requests, and offset paging would show one twice and the other never.
- A page past the end is an empty `items` with `hasNextPage: false`, not an error.
- An unknown `athleteId` is still `404 ATHLETE_NOT_FOUND`, not an empty page.

### Every purchase now says who it is for

`PackagePurchaseResponse` gains two fields, after `athleteProfileId`:

```diff
  "athleteUserId": "…",
  "athleteProfileId": "…",
+ "athleteName": "Nadia Hassan",
+ "athleteEmail": "nadia@example.com",
  "packageOptionId": "…",
```

**Render the label as `athleteName ?? athleteEmail ?? "Athlete"`.**

- `athleteName` is **null for an athlete who registered but never finished Complete Profile** —
  the same state `AthleteListItem.fullName` reports null for. This is the case the email is
  there for, and it preserves what the app already does when it falls back to the address.
- `athleteEmail` is present in every case the API can currently produce. It is nullable only
  because no foreign key ties a purchase to a user row: if one ever went missing, the purchase is
  still returned with both fields null rather than being **dropped from payment history**, which
  is what a stricter join would have done silently.
- The name is read **at request time, not snapshotted**. Renaming an athlete updates their whole
  purchase history. The money fields — `packageName`, `sessionCount`, `features`, `priceMinor` —
  are still frozen at selection and are unaffected; who someone is was never part of that bargain.

The fields appear consistently on **every** shape that carries a purchase, so a name shown in the
list does not disappear when the coach confirms the payment:

```
GET  /api/v1/purchases                 → items[].athleteName / athleteEmail
GET  /api/v1/purchases/{id}            → athleteName / athleteEmail
POST /api/v1/purchases/{id}/mark-paid  → purchase.athleteName / athleteEmail   (both branches,
                                          including the idempotent alreadyPaid: true repeat)
POST /api/v1/me/purchases              → athleteName / athleteEmail
GET  /api/v1/me/purchases/current      → athleteName / athleteEmail
```

**This removes the athlete-directory fetch the payments screen currently does** to resolve names,
and with it the bug where a purchase confirmed after a token refresh rendered as the literal
`"Athlete"` because the cached name map had been rebuilt empty.

### Change Password signs this device out — the app must handle it

Not a change; it has always behaved this way, and it is written down here because the Profile
screen is about to call it.

`POST /api/v1/auth/change-password` returning **200 revokes every refresh token for the user,
including the one the calling app is holding.** There is no new token pair in the response and
none to ask for: `/auth/refresh` will reject the stored token with `401 INVALID_REFRESH_TOKEN`.

On success the app must **clear its stored tokens and auth state and route back to Login.**
Showing a success message and staying put leaves the app holding credentials that are already
dead — the access token keeps working for up to its remaining 15 minutes, so the failure surfaces
later, in whatever screen happens to need a refresh first.

This is deliberate, and matches password reset: changing a password is how someone responds to
another person having it, so every other session has to end. The same applies to the device that
made the change.

---

## Phase 10 — Admin Profile: device time-zone sync and personal information

**Additive, with one field added to an existing shape.** Three new endpoints, four new schemas,
one new error code, no migration. Nothing was removed and no field changed type, so an older
build keeps working — but the app cannot implement the new Profile screen without the pieces
below.

```
PUT  /api/v1/auth/me/timezone      any signed-in user
GET  /api/v1/auth/me/profile       Admin only
PUT  /api/v1/auth/me/profile       Admin only
```

### `/auth/me` gains `timeZone`

```diff
  {
    "id": "…", "role": "Admin", "status": "Active",
    "fullName": "Nadia Hassan", "email": "coach@…", "coachId": "…",
    "profileCompleted": true, "athleteListSort": "NameAscending",
    "minimumSupportedAppVersion": "1.0.0",
+   "timeZone": "Africa/Cairo"
  }
```

Non-null always; `UTC` for a user whose zone has never been set.

### Time zone is synchronised from the device, never chosen

**There is no time-zone setting in the app, and the coach is never asked.** The zone exists
because the Admin dashboard computes week, month and year boundaries in it — a session at 00:30
Cairo on the 1st belongs to that month, not the previous one — so it has to follow the device.

The flow, and the only one the backend supports:

1. On start-up, read `timeZone` from `GET /api/v1/auth/me`.
2. Detect the device zone as an **IANA** id (`Africa/Cairo`).
3. If and only if they differ, `PUT /api/v1/auth/me/timezone` with `{"timeZone": "Africa/Cairo"}`.

```json
{ "timeZone": "Africa/Cairo" }
```

**The value is stored and returned byte-for-byte as sent.** That is deliberate and is what makes
step 3 settle after one call: the server does not rewrite `Africa/Cairo` into the platform's own
`Egypt Standard Time`, which would never match the device and would re-sync on every launch.

`400 TIME_ZONE_INVALID` for anything the server cannot resolve — the same code the Scheduling
module already returns for a bad booking zone, so the app needs no new case. It is **refused
rather than ignored** on purpose: the dashboard's own resolver falls back to UTC silently, so a
bad value that got through would surface only as quietly wrong figures. Repeating a zone that is
already stored is a no-op and still returns `200`.

Athletes may call it and the value is stored, but nothing reads an athlete's zone yet.

### The Admin profile is its own shape, not more of `/auth/me`

```json
{ "id": "…", "fullName": "Nadia Hassan", "email": "coach@…", "phone": "+20 100 123 4567" }
```

`GET` returns it; `PUT` takes `{ "fullName", "phone" }` and returns the same shape as stored.

Kept separate on purpose. `/auth/me` answers *who is signed in and where does the app route
them*: it is called on every start-up and drives routing, forced upgrade and the sync above.
Profile fields are read when a screen opens and written when a form is saved. One response
serving both lifetimes would put contact details on the session-restore path.

- **`fullName` is required.** Blank is `400 VALIDATION_FAILED`. The domain refuses it too, because
  the contract promises `profileCompleted: true` implies a non-null name and the Admin is
  complete from creation — an edit must not be able to empty it.
- **`phone` is optional.** Send `null` or `""` to clear it; it reads back as `null` either way,
  never `""`. Digits and `+ ( ) - .` only, up to 40 characters — deliberately loose, because the
  number is displayed and copied, not dialled.
- **`email` is read-only.** Returned so the screen can show it, and absent from the request. It is
  the login identity and the unique key on the user, so changing it needs re-verification and
  re-issued tokens — a feature of its own, not a field on this form.
- Both fields are stored **trimmed**, so render from the response rather than from what was sent.
- No profile picture and no professional title exist in this API. The UI document lists both;
  neither has a column, and neither is in scope here.

### Not changed

`NotificationPreferences` remains unused and unexposed. (`PackagePurchaseResponse` gained an
athlete name and email in Phase 10b, immediately above.)

---

## Phase 9 — Admin Home dashboard

**Purely additive.** One new endpoint, four new schemas, no new error codes. **No existing shape
changed**, and no migration: the dashboard reads what Phases 5, 6 and 8 already store.

```
GET /api/v1/dashboard/admin?period=Monthly&todayLimit=3         Admin only
```

One aggregate endpoint rather than one per card, because the screen renders as a unit: three
separate calls can interleave with a session being marked attended and paint a header that
contradicts the list beneath it.

### The shape

```json
{
  "statistics": {
    "period": "Monthly",
    "timeZone": "Africa/Cairo",
    "fromUtc": "2026-02-28T22:00:00Z",
    "toUtc":   "2026-03-31T22:00:00Z",
    "attendedSessions": 3,
    "totalMinutes": 195,
    "onlineSessions": 1,
    "faceToFaceSessions": 1,
    "observationSessions": 1,
    "onlineMinutes": 60,
    "faceToFaceMinutes": 90,
    "observationMinutes": 45
  },
  "todaySessions": [
    {
      "sessionId": "…",
      "athleteUserId": "…",
      "athleteName": "Dash Athlete",
      "scheduledStartUtc": "2026-03-13T12:00:00Z",
      "scheduledEndUtc":   "2026-03-13T13:00:00Z",
      "durationMinutes": 60,
      "deliveryType": "Online"
    }
  ]
}
```

### Periods are calendar periods, and the week starts Monday

`period` is `Weekly | Monthly | Yearly | AllTime` and defaults to **`Monthly`**. An unrecognised
value is `400`, not a silent fallback.

| Period | Window |
|---|---|
| `Weekly` | The current week, **starting Monday** |
| `Monthly` | The current month, from the 1st |
| `Yearly` | The current year, from 1 January |
| `AllTime` | No date bound at all |

These are **calendar** periods, not rolling ones. "Last 7 days" would change yesterday's number
today for no reason the coach did, which reads as a bug rather than a report.

`fromUtc` and `toUtc` are the resolved window, echoed back so the app can label the card without
recomputing it and risking a different answer than the server used. Both are **null for
`AllTime`**. `toUtc` is **in the future** for a period still running — the window is the whole
calendar period, not the part of it that has already happened.

### Boundaries are computed in the Admin's own time zone

`User.TimeZone` has been stored since the first migration and read by nothing. **This is the
first thing to honour it.** Period boundaries are worked out in the Admin's local calendar and
then converted to UTC for the query.

It matters: the coach is in Cairo (UTC+2/+3), so March begins at **`2026-02-28T22:00Z`**, not at
midnight UTC on the 1st. A session at 00:30 Cairo on 1 March is 22:30 UTC on 28 February —
bounded in UTC it would be filed under February, and the coach's own count would disagree with
the dashboard every month.

`statistics.timeZone` reports the zone actually used. If the stored value is not one the server
recognises it **falls back to UTC** rather than failing the request, and the response says so —
a dashboard that 500s because somebody typed a zone badly is worse than one that reports UTC
visibly. Both IANA (`Africa/Cairo`) and Windows (`Egypt Standard Time`) ids resolve.

### Every statistic counts attended sessions only

**`Attended` and nothing else.** `Scheduled` has not happened, `Cancelled` never will (BR-06),
and **`NoShow` is deliberately excluded** — the coach's time was spent but the session was not
delivered, and a figure labelled "attended" that counts absences is one nobody can reconcile.

A session belongs to the period **it happened in** (`scheduledStartUtc`), not the period the
coach got round to marking it in. Windows are half-open, so a session exactly on a boundary
lands in one period and never in both.

`onlineSessions`, `faceToFaceSessions` and `observationSessions` use the **identical** filter, so
they always sum exactly to `attendedSessions`. A breakdown that does not add up to its own total
is a bug report waiting to happen; a test pins the identity for all four periods.

### Coaching time is minutes, not decimal hours — in total and per delivery type

Four minute fields, all **integer counts of minutes** summed from each session's stored
`durationMinutes` over the same window and the same attended-only filter:

| Field | Covers |
|---|---|
| `totalMinutes` | All attended sessions in the period |
| `onlineMinutes` | Attended Online sessions |
| `faceToFaceMinutes` | Attended Face-to-Face sessions |
| `observationMinutes` | Attended Observations |

**The invariant, guaranteed for every period:**

```
onlineMinutes + faceToFaceMinutes + observationMinutes == totalMinutes
```

A test pins it across all four periods, and both the counts and the minutes are folded from one
grouped database result — the same rows added up two ways — so a breakdown cannot drift from its
own total.

**Per-type minutes are sent rather than derived, because they cannot be recovered from the
counts.** Sessions of one type are not the same length as sessions of another: across All Time
the fixture holds three online sessions of 60, 30 and 120 minutes, so scaling the overall average
by the count gives 3 × (345 ÷ 5) = 207, not the true 210. A test pins that too.

Format for display only — 90 becomes **"1h 30m"**. Keep the integer for any arithmetic. Same
reasoning as money being an integer count of piastres: a decimal in JSON becomes a Dart `double`,
and the error that is invisible on one value shows up the first time a column is summed. There is
deliberately **no `totalHours`**, and no `...Hours` field of any kind; a test asserts their
absence.

This resolves open decision **A-02** — the source for the hours report is the duration already
stored on the session.

### Today's sessions never move with the period

`todaySessions` contains Scheduled sessions whose start falls on the Admin's current local
calendar day, ordered by `scheduledStartUtc`. Sessions remain present after their start or end
passes and leave only when their status becomes `Attended`, `NoShow`, or `Cancelled`.

**It is independent of `period`.** Switching Weekly to Yearly changes the numbers above and never
this list: what is coming next does not depend on how far back the coach is looking. A test
asserts the list is byte-for-byte identical across all four periods while the statistics change.

Defaults to **3**. `todayLimit` is clamped to 1–20 rather than rejected, matching `/sessions` and
the athlete list — a limit outside the range is a client bug that should still render a screen.

### `athleteUserId`, named in full on purpose

Each card carries **`athleteUserId`** — the athlete's **USER** id, which is what
`GET /api/v1/athletes/{athleteId}` takes. **This is the id to navigate to Athlete Profile with.**

The profile id is deliberately **absent**. The two ids are different rows and are not
interchangeable — `athleteProfileId` is what sessions and packages are keyed by — and the card
exists to open a profile, so it carries only the id that does that. A test asserts
`athleteProfileId` is not present, so nobody can start depending on it by accident.

> **Naming note.** The existing `/athletes/{athleteId}` routes and `AthleteListItem.Id` still use
> the bare name `athleteId`/`id` for the user id, which is less explicit than this. Renaming them
> is a breaking change across roughly ten endpoints and is **not** part of this phase; it is
> recorded as an open contract decision.

`athleteName` is never null, falling back to the athlete's email while `fullName` is null —
the same rule every other session-rendering endpoint follows.

`deliveryType` and `scheduledStartUtc` are named to match `SessionResponse` rather than
introducing a second word for one concept.

### Not in this phase

**Package alerts, paid/unpaid totals and expenses are deferred, not dropped.** They remain in
Phase 9's product scope; they are simply not in this response because the current Admin Home does
not display them, and expenses are not built at all. Adding them later is additive and needs no
change to what is here.

The note preview that an earlier draft of this phase described — a snippet of the athlete's most
recent previous session note on each upcoming card — was **removed from scope before
implementation** and is not built. No note lookup and no index for one exist.

### Mobile integration notes

1. **Regenerate the client.** Additive: four new schemas and one new enum (`DashboardPeriod`).
2. **Send `period` explicitly** rather than relying on the `Monthly` default, so the screen and
   the request cannot drift apart. An unknown value is a `400`.
3. **Do not compute the window.** Label the card from `fromUtc`/`toUtc`, which are the exact
   bounds the numbers came from. Both null means All Time.
4. **Minutes are integers; format only at display.** `totalMinutes` and the three per-type
   fields are whole minutes — render 90 as "1h 30m". Keep the integer for any arithmetic, and do
   **not** derive per-type minutes from the counts: they are not recoverable that way, which is
   why the server sends them.
5. **Do not re-fetch upcoming when the period changes.** It cannot change. One call repaints the
   statistics only.
6. **Navigate to Athlete Profile with `athleteUserId`.** Not a profile id, and there is no
   `athleteProfileId` on these cards.
7. **Expect `toUtc` in the future** for a running period. It is the end of the calendar window,
   not "now".
8. **`timeZone` is worth surfacing in support**, not in the UI: if a coach reports a week looking
   wrong, that field says which zone the server used and whether it fell back to UTC.

---

## Phase 8 — Package purchase and manual payment

**Purely additive.** Six new endpoints, three new schemas, three new error codes. **No existing
shape changed** — `PurchasedPackageResponse`, `PackageOptionResponse`, `CatalogueItemResponse`
and `SessionResponse` are all byte-for-byte what they were. Nothing the app already reads moved.

This is the money half of the package model that Phase 4 deferred and Phase 6 left a hole for.
The flow the product actually has: the athlete picks an option and gets a **pending** request
plus the coach's InstaPay details; they pay outside this platform, which never sees the money;
the Admin confirms receipt, and **only then does the package exist**.

### C-01 is closed: `Pending | Paid`

The open decision — three values from the Product Specification (`Unpaid | PartiallyPaid |
Paid`) or two from the UI document (`Pending | Paid`) — is **resolved as two**, on the client's
ruling. `PartiallyPaid` does not exist and cannot be represented: nothing in this product can
record a part payment. There is also **no cancelled state**.

The status lives on the **purchase**, not on the package. A `PurchasedPackage` deliberately did
**not** gain a `paymentStatus` field, because a package is created only when its purchase turns
`Paid` — so the field would read `Paid` on every row that could ever exist, and a field that
never varies is one that drifts. The Athlete Profile's payment badge reads the athlete's latest
purchase.

This supersedes `software-architecture.md` §6.4 (`PaymentStatus: Unpaid, PartiallyPaid, Paid`),
§6.2 (a `PaymentStatus` column on the purchased package) and §4.9 of the specification
("Admin can mark payment as Unpaid, Partially Paid, or Paid"). Those documents have been
amended; where any other copy still disagrees, this changelog is what shipped.

### The endpoints

| Method | Path | Role | Purpose |
|---|---|---|---|
| POST | `/api/v1/me/purchases` | T | Select an option; creates or replaces the pending request |
| GET | `/api/v1/me/purchases/current` | T | The athlete's pending purchase, else their latest |
| GET | `/api/v1/purchases` | A | Every purchase, filterable by `status` and `athleteId` |
| GET | `/api/v1/purchases/{id}` | A | One purchase |
| POST | `/api/v1/purchases/{id}/mark-paid` | A | Confirm payment; creates the package |
| GET | `/api/v1/payments/instapay-instructions` | B | QR code, payment link, instructions |

**These are `/purchases`, not the `/payments` of architecture §14.7.** That section was drawn
for a different model — a separate append-only `Payments` table with the package's payment
status derived from the sum of confirmed payments. With one manual confirmation and two states,
the purchase *is* the payment record, so there is nothing for a `/payments` collection to return
that `/purchases` does not. `PATCH /packages/{id}/payment-status` and `POST
/packages/{id}/payments` from that section **do not exist and will not**. Only
`/payments/instapay-instructions` kept its §14.7 path, unchanged.

**Expenses are not in this phase.** `/expenses` from §14.7 is not built.

### The price is snapshotted, and never sent by the client

`CreatePurchaseRequest` has exactly one field:

```json
{ "packageOptionId": "…" }
```

There is no price, no name, no session count and no feature list in the request, and sending
them anyway does nothing — a test pins that. The server resolves the athlete's effective price
with the **same Phase 4 rule** that produced the number already shown in `GET /api/v1/catalogue`
(custom override → loyalty → default, with loyalty rounded to the nearest tenth of a pound), and
then **copies** the name, session count, ordered features, price and currency onto the purchase.

**Flutter must not calculate loyalty, custom pricing, discounts or rounding.** It does not know
the rule and must not learn it. If a price looks wrong, it is a backend bug.

Because the values are copied rather than looked up, **editing the catalogue option or the
athlete's pricing afterwards cannot change a purchase that already exists**. A test renames,
reprices and re-features an option after selection and asserts the purchase and the package it
later produces are untouched. `packageOptionId` on the response is provenance only, and is
`null` if the option was deleted — the snapshot above it is complete, so the app never needs to
follow it.

Money is an integer count of piastres, as everywhere else. `priceMinor: 400000` is 4,000.00 EGP.
Divide by 100 for display, never for arithmetic.

### One pending purchase per athlete, and how a wrong choice is corrected

An athlete may hold **at most one** pending purchase. Posting a *different* option while one is
pending does not open a second request and is not an error — it **replaces the selection on the
existing one**, keeping its id and re-pricing it under today's rules:

- **201 Created** — a new pending request.
- **200 OK** — the existing pending request, revised. Same `id` as before.

Both return the same `PackagePurchaseResponse`, so the app can treat them identically and simply
render the body; the status code is only there for clients that want to tell the cases apart.

This exists because **there is no Cancel action and no `Cancelled` status**. Without replacement
an athlete who tapped the wrong package would be stuck behind their own request until the coach
intervened. Replacement is allowed **only while `Pending`** — once paid, the snapshot is the
record of what somebody paid for and nothing may edit it.

### `Pending → Paid` is the only transition, and it is idempotent

`POST /api/v1/purchases/{id}/mark-paid` is Admin-only and does all of this in **one
transaction**:

1. Records who confirmed it (`paidByUserId`, from the token) and when (`paidAtUtc`).
2. Creates the `PurchasedPackage` **from the stored snapshot** — the catalogue is not consulted.
3. Links the two (`purchasedPackageId`).
4. Re-checks **BR-03**, one active package per athlete.

The response carries both, as they stand afterwards:

```json
{
  "purchase":    { "...": "PackagePurchaseResponse, now Paid" },
  "package":     { "...": "PurchasedPackageResponse, Active" },
  "alreadyPaid": false
}
```

Both are returned rather than left for the app to re-read, for the same reason Mark as Attended
returns the session and the package together: they changed together, and a re-read can
interleave with another change.

**Repeating the request is safe and is not an error.** A second call returns `200` with the same
purchase, the **same `package.id`**, and `alreadyPaid: true`. It never produces a second package
— not on a double tap, not on a retry after a timeout, and not under genuine concurrency: a test
fires eight simultaneous confirmations and asserts exactly one did the work, all eight named the
same package, and the database holds one.

> **Note the difference from Phase 6.** Repeating `POST /sessions/{id}/attend` is `409
> SESSION_ALREADY_ATTENDED` — do not retry. Repeating `mark-paid` is `200` — safe to retry.
> Attendance consumes something and must never do it twice; confirming a payment is a statement
> of fact that is either already recorded or not. Do not copy the attendance retry logic here.

**There is no way back.** A paid purchase never returns to `Pending`. There is no cancel, no
reopen and no unpay — no such route exists, which a test asserts by calling four of them and
getting 404 each time. Corrections and refunds are outside this scope; today they are a database
operation, not an API call.

**The athlete never activates a package.** There is no athlete-facing endpoint that creates,
activates or pays for one. The only way a package comes into existence is an Admin confirming a
purchase, or an Admin recording one directly.

### BR-03 is enforced twice, and a conflict leaves the purchase Pending

An athlete with an active package cannot buy the next one until it is closed or runs out.

- **At selection** — `POST /me/purchases` returns `409 ACTIVE_PACKAGE_EXISTS`. Early, so the
  athlete is told *before* they are sent to InstaPay rather than after they have paid.
- **At confirmation** — `mark-paid` returns `409 ACTIVE_PACKAGE_EXISTS`, and **the purchase is
  left `Pending`**, with `purchasedPackageId` and `paidAtUtc` still null. Nothing is half-done.
  Close the current package and confirm again; a test walks exactly that recovery.

The second check is not redundant: an Admin can record a package directly while a request sits
pending, which is precisely the window it covers.

### Admin-recorded packages now have payment history

`POST /api/v1/athletes/{athleteId}/packages` — the Phase 6 endpoint where the Admin records a
sale directly — **still exists and is unchanged in request and response**. It now also writes a
`Paid` purchase beside the package it creates, in the same transaction, with
`origin: "AdminDirect"`.

Without this, the payments screen would be blind to every package that did not come through the
app, and "is this athlete paid up?" would have two different answers depending on which screen
asked. Such a purchase is born `Paid` because recording it *is* the confirmation — there is
nothing to await.

`origin` is therefore on every purchase:

| `origin` | Means |
|---|---|
| `Athlete` | Chosen in the app, confirmed by the Admin after an InstaPay transfer |
| `AdminDirect` | Recorded by the Admin — cash, bank transfer, agreed off-app |

**Packages that existed before this phase were backfilled** as `Paid` / `AdminDirect` purchases,
so the payments screen is complete from day one rather than starting empty beside athletes who
are visibly training. Two fields on a backfilled row cannot be recovered and were not invented:

- **`paidByUserId` is `null`.** Which Admin confirmed the money is not recorded anywhere, and
  naming the seeded Admin would be a guess written into an audit trail.
- **`features` is an empty array.** The snapshot must be what the athlete was shown at purchase
  time; the option's features today may have been edited since, so copying them now would
  fabricate a snapshot rather than restore one.

A legacy row is therefore recognisable as `origin: "AdminDirect"` with `paidByUserId: null`.
**The app must tolerate an empty `features` array** on a paid purchase and fall back to the
package name and session count.

### InstaPay is configuration, not code

`GET /api/v1/payments/instapay-instructions` is available to **both roles** — the athlete needs
somewhere to pay, and the Admin needs to see what the athlete is being shown.

```json
{
  "qrImageUrl":      "https://…/instapay-qr.png",
  "paymentUrl":      "https://ipn.eg/S/…",
  "recipientName":   "Beyond Movement",
  "recipientHandle": "beyondmovement@instapay",
  "instructions":    ["Open InstaPay and scan the QR code.", "…"]
}
```

Every value comes from configuration (`Payments:InstaPay:*`) and **none of it is hard-coded**.
The destination is the coach's own, it can change without an app release, and a payment
destination baked into a binary is one that cannot be corrected. **The app must read it from
here and must not embed it.**

- Any field may be `null` when not configured; `instructions` is an ordered list and may be
  empty. Render the steps in the order given.
- `qrImageUrl` is an absolute URL served **without authentication**, because an image request
  cannot carry a bearer token.
- Until real values are supplied the endpoint returns **`503 INSTAPAY_NOT_CONFIGURED`**. That is
  a 503 and not a 404 on purpose: the feature exists and will work once the coach's details are
  in. **Show a "contact your coach" state and keep the Pay button** — do not treat it as a
  missing feature and hide it permanently.

The platform never proxies InstaPay, never sees a transaction, and never verifies one
automatically (**BR-14**). It hands the athlete a destination and waits for the Admin.

### Error codes added

| Code | Status | Meaning |
|---|---|---|
| `PURCHASE_NOT_FOUND` | 404 | No such purchase, **or it belongs to another coach** |
| `INSTAPAY_NOT_CONFIGURED` | 503 | Payment details have not been supplied yet |

Only two. There is deliberately **no** code for "this purchase is already paid": no request can
produce that state. Repeating `mark-paid` is an idempotent `200`, and an athlete can only revise
a purchase that is still `Pending`. A 409 no client can receive would only invite handling for a
case that cannot happen, so it is not in the contract.

Codes the catalogue already owns are **reused rather than duplicated** with a payment-flavoured
name — two names for one condition is how clients end up handling only one of them:

| Code | Status | When |
|---|---|---|
| `PACKAGE_OPTION_NOT_FOUND` | 404 | Unknown option, or another coach's |
| `PACKAGE_OPTION_ARCHIVED` | 409 | The option was withdrawn from sale |
| `ACTIVE_PACKAGE_EXISTS` | 409 | BR-03, at selection **and** at confirmation |
| `ATHLETE_NOT_FOUND` | 404 | `?athleteId=` names an athlete this coach does not have |
| `CONCURRENCY_CONFLICT` | 409 | Two selections raced; retry, and the retry revises |
| `VALIDATION_FAILED` | 400 | Missing or empty `packageOptionId` |

### Authorization

- `/api/v1/purchases*` is **Admin only**. An athlete reaching one gets **403**, including for
  their own purchase — listing every purchase and confirming payment are the coach's, and an
  athlete must never mark their own paid. A test asserts all three routes.
- `/api/v1/me/purchases*` is **athlete only**; an Admin gets **403**. It is always scoped to the
  token and takes no athlete id, so an athlete cannot name another's purchase.
- Another coach's purchase is **404, not 403**, so an id cannot be probed for existence.
- `?athleteId=` with an unknown athlete is **404 `ATHLETE_NOT_FOUND`**, not an empty list — an
  empty list is a real answer, and a bad id must not be mistaken for one.

### Mobile integration notes

1. **Regenerate the client.** Additive, but there are three new schemas and two new enums
   (`PurchasePaymentStatus`, `PurchaseOrigin`).
2. **Never compute a price.** Send `packageOptionId` and render `priceMinor` / `currency` from
   the response. Loyalty, overrides and rounding are server-side and are not reproducible in the
   app by design.
3. **Render the purchase from its snapshot, not from the catalogue.** A purchase carries its own
   name, session count and features precisely so it stays correct after the option changes. Do
   not re-fetch the option to fill in a purchase screen.
4. **Selecting again replaces.** Do not add a "cancel my request" affordance — there is no such
   endpoint. Let the athlete pick a different package; the pending request follows. Expect `201`
   the first time and `200` after, with the same id.
5. **`mark-paid` is safe to retry.** On a network timeout, resend it. Use `alreadyPaid` to decide
   whether to show a "payment confirmed" toast a second time. Do **not** copy the Phase 6
   attendance retry logic, which must not be retried.
6. **Handle `409 ACTIVE_PACKAGE_EXISTS` on both screens** — when the athlete selects, and when
   the Admin confirms. On the Admin side the purchase is still pending, so the correct prompt is
   "close the current package first", not an error state.
7. **Payment instructions can be `503`.** Keep the Pay button and show a "contact your coach"
   state. Any field in the payload may be `null`; `instructions` is ordered and may be empty.
8. **Tolerate an empty `features` array** on paid purchases — backfilled legacy rows have one.
9. **The athlete cannot activate a package.** After confirmation, `GET /api/v1/me/package` starts
   returning the new package; that is the athlete's signal, not anything they trigger.
10. **The Athlete Profile payment badge** comes from the athlete's latest purchase
    (`GET /api/v1/purchases?athleteId=…`, newest first), not from a field on the package — there
    is no `paymentStatus` on `PurchasedPackageResponse` and there will not be one.

### Not in this phase, deliberately

Expenses, payment reminder notifications, the financial dashboard, refunds, partial payments,
cancellation, editing a package's price, and any automatic InstaPay verification. **Phase 7
(To-Dos) is deferred** and was not started.

---

## Phase 6E — An observation's deduction becomes the Admin's explicit choice

**Breaking, in both directions.** `CreateObservationRequest` gains a required field,
`SessionResponse` gains one, and `AthleteListItem` gains one. Regenerate the Flutter client
before building against this.

### `AthleteListItem` now carries `athleteProfileId`

`GET /api/v1/athletes` previously returned only `id`, the athlete's **user** id. Creating an
observation needs the **profile** id, so the app had no way to get from "coach picked an athlete"
to `POST /sessions/observations` without a second lookup it should never have needed.

Every row now carries both:

```json
{
  "id": "…",                 // user id — what /athletes/{athleteId} paths take
  "athleteProfileId": "…"    // profile id — what sessions and packages are keyed by
}
```

`athleteProfileId` is a required, non-null UUID on every row. It cannot be absent: the list is a
join over `AthleteProfiles`, so a row without one cannot exist.

**They are different ids and are not interchangeable.** Posting `id` where `athleteProfileId` is
wanted returns 404 — the athlete is looked up by profile, so a user id simply does not match
anything. That is asserted in the integration suite in both directions, because the failure is
otherwise a runtime 404 in the app rather than anything a type checker would catch.

Recording an observation now asks the Admin a question instead of inferring the answer from the
clock. **This replaces the BR-07 duration rule entirely** — how long an observation ran no longer
has any bearing on what it deducts.

### The request

```json
{
  "athleteProfileId": "…",
  "startUtc": "2026-08-30T08:00:00Z",
  "endUtc": "2026-08-30T09:30:00Z",
  "locationOrPlatform": "Tournament venue",
  "deductSession": true
}
```

`deductSession` is **required** and has no default. Omitting it or sending null is 400
`VALIDATION_FAILED` — an unanswered question must not quietly become "no", which is exactly the
failure mode the old duration rule had.

**Creating an observation still deducts nothing**, whichever way the flag is set. The session is
created `Scheduled`, a booking never deducts (BR-04), and the choice is stored and applied later.

**The dates may be in the past or the future.** An observation is arranged directly with the
athlete, so the Admin may record one already carried out or one agreed for next week. This was
always accepted by the validator; it is now guaranteed and under test, and the wording that
described observations as recorded "after the fact" has been corrected throughout.

`startUtc`/`endUtc` validation is otherwise unchanged: both UTC, in order, and no more than
24 hours apart.

### The response

`SessionResponse` gains `observationDeductsSession`:

```json
{ "observationDeductsSession": true }
```

A boolean on every session whose `deliveryType` is `Observation`, and **null** on `Online` and
`FaceToFace`, which follow BR-05 and have no such choice to report. OpenAPI cannot express
"required for this delivery type", so it is nullable in the schema — but a null on an Observation
is a contract violation, not a "no". Surface it rather than guessing.

### What it deducts now

| Case | Consumes | Rule |
|---|---|---|
| Ordinary session, attended | 1 | BR-05, unchanged |
| Observation attended, created with `deductSession: true` | 1 | BR-07, as chosen |
| Observation attended, created with `deductSession: false` | 0 | BR-07, as chosen |
| Observation created, past or future date | 0 | BR-04 — creating never deducts |
| No-show, `deductSession: true` | 1 | Explicit coach decision, unchanged |
| No-show, `deductSession: false` | 0 | Explicit coach decision, unchanged |
| Booking, and cancellation before attendance | 0 | BR-04, BR-06 |

`consumedSessionCount` is still decided server-side and is still authoritative. The app must not
compute it.

### Two fields named `deductSession`

They are not the same field, they are not interchangeable, and neither overrides the other. One
stores an **intent**; the other makes an **immediate decision**:

| Field | What it is | Decided | Applies |
|---|---|---|---|
| `CreateObservationRequest.deductSession` | The observation's stored deduction **intent** | When the observation is recorded | Only if that observation is later marked **Attended** |
| `MarkAttendanceRequest.deductSession` | An **immediate** deduction decision | At the moment of marking | When marking **any** session `NoShow` — observation or not |

So an observation created with `deductSession: false` **can still consume one** if it is
subsequently marked `NoShow` with `deductSession: true`. That is not a conflict being resolved:
the stored intent is scoped to Attended, the observation was never attended, and so the intent is
simply not the question being answered. The stored value is left unchanged by the no-show and is
still reported as `observationDeductsSession: false` afterwards.

Both directions are covered by named integration tests, so neither can be quietly broken.

### One widened error surface

A short observation can now deduct, so marking one attended can now return 409
`ACTIVE_PACKAGE_NOT_FOUND` or 409 `NO_SESSIONS_REMAINING` — outcomes an observation of 60 minutes
or less could never previously produce. Everything else about attendance is untouched: the same
single transaction, the same exactly-once guarantee, the same `CONCURRENCY_CONFLICT` on a race,
and an unchanged `AttendanceResponse`.

### Migration

`AddObservationDeductsSession` adds a nullable `ObservationDeductsSession` column to `Sessions`,
backfills existing observations from the rule that was in force when they were recorded
(`DurationMinutes > 60`), and then adds a check constraint holding the column non-null exactly
when `DeliveryType = 'Observation'`. The backfill runs **before** the constraint on purpose, and
it is what keeps already-attended observations agreeing with the package balance they actually
moved.

---

## Phase 6 — Attendance, session notes and purchased packages

> **Superseded in part by Phase 6E above.** The observation duration rule described in this
> section no longer applies; an observation deducts according to the Admin's explicit choice.
> `SessionResponse` and `CreateObservationRequest` have each gained a field since this was
> written, so read Phase 6E for their current shape.

Marking a session attended is the only thing in this product that consumes something the athlete
paid for, so this phase is mostly about making that happen **exactly once**. Everything else here
exists to support it.

**Nothing from Phase 5 changed shape.** `SessionResponse` is byte-for-byte what it was, and no
existing field moved or was removed. The two changes to things the app already reads are both
additive and are listed under "What changed in existing shapes" below.

### Purchased packages now exist

Phase 4 shipped a **catalogue** — `PackageOption`, per-athlete prices, loyalty. It deliberately
did not ship the thing an athlete *owns*, and attendance has nothing to deduct from without one,
so the purchase model lands here.

| Method | Path | Role | Purpose |
|---|---|---|---|
| POST | `/api/v1/athletes/{athleteId}/packages` | A | Record a purchase |
| GET | `/api/v1/athletes/{athleteId}/packages` | A | Package history, newest first |
| GET | `/api/v1/athletes/{athleteId}/packages/active` | A | Current package and balance |
| GET | `/api/v1/packages/{id}` | A | One package |
| POST | `/api/v1/packages/{id}/close` | A | End a package early |
| GET | `/api/v1/me/package` | T | The athlete's own active package |

`athleteId` is the athlete's **user** id, matching every other `/athletes/{athleteId}` route.
`athleteProfileId` on the response is the **profile** id, which is what the session endpoints use.
They are different ids and the app needs both.

**The price is not in the request and cannot be.** It is computed server-side from the option's
default price, the athlete's loyalty flag and any override — the same `PackagePricing` rule that
produced the number the athlete was already shown — and then **copied onto the package as paid**.
Renaming, repricing or archiving the catalogue option afterwards never reaches a purchase. An
Admin who could send a price could send a different one from the one the athlete was quoted.

`remainingSessions` is sent even though it is `totalSessions − usedSessions`, so the number the app
displays and the number the server deducts against are the same arithmetic done once. It can
legitimately be `0`; the UI shows **"New sessions pending"** for that (architecture C-04), but the
field stays a number.

**BR-03 — one active package per athlete** — is now enforced, by a partial unique index rather
than a check in a handler, because two Admin devices purchasing at the same moment are two
transactions and only the database sees both. A second purchase while one is active is
409 `ACTIVE_PACKAGE_EXISTS`; close the current one first. A package that runs out becomes
`Completed` on its own, which is what frees the athlete to buy the next one.

**Not here, deliberately:** a package has no payment status and there is no endpoint to edit its
price. Payment status is derived from confirmed payments, which are Phase 8 and do not exist, and
which values it takes is still open decision C-01.

### Mark as Attended

`POST /api/v1/sessions/{id}/attend` — Admin only. The request now uses the dedicated
`AttendanceOutcome` enum (`Attended | NoShow`) rather than the broader `SessionStatus` enum.
`outcome` still defaults to `Attended`; `Cancelled` is not representable in this request because
cancelling also has to reach Calendly and has its own endpoint.

No-show deduction is now an explicit per-session decision:

```json
{ "outcome": "NoShow", "deductSession": true }
```

`deductSession` is required and must be a boolean for `NoShow`; `true` consumes exactly one
session and `false` consumes none. It must be omitted for `Attended`, whose deduction remains a
server-side consequence of the ordinary-session and observation-duration rules. Supplying it for
`Attended`, omitting it for `NoShow`, or sending it as null returns 400 `VALIDATION_FAILED`.

> Since Phase 6E, an attended **observation** follows the `deductSession` choice made when it was
> recorded, not a duration rule. An ordinary attended session still follows BR-05.

The response carries the session **and** the package, both as they now stand after one
transaction:

```json
{
  "session":  { "...": "the same SessionResponse shape as everywhere else" },
  "consumedSessionCount": 1,
  "package":  { "...": "PurchasedPackageResponse, or null" },
  "progress": { "packageId": "…", "sessionNumber": 7, "totalSessions": 12, "remainingSessions": 5 }
}
```

Both are returned rather than left for the client to re-read, because they changed together and
sending them together is the only way the app can show a state that actually existed — a re-read
can interleave with another change. `package` and `progress` are null when the session consumed
nothing and the athlete has no active package.

**How much it deducts is decided server-side** and reported as `consumedSessionCount`. The app
must not compute it:

| Case | Consumes | Rule |
|---|---|---|
| Ordinary session, attended | 1 | BR-05 |
| Observation attended, created with `deductSession: true` | 1 | BR-07 — see Phase 6E |
| Observation attended, created with `deductSession: false` | 0 | BR-07 — see Phase 6E |
| No-show, `deductSession: true` | 1 | Explicit coach decision for this session |
| No-show, `deductSession: false` | 0 | Explicit coach decision for this session |
| Booking, and cancellation before attendance | 0 | BR-04, BR-06 |

**Exactly-once is what the error codes are for.** These are not failures to retry past:

| Code | Status | Means |
|---|---|---|
| `SESSION_ALREADY_ATTENDED` | 409 | The deduction has already happened, once. Re-read, do not retry. |
| `SESSION_ALREADY_RESOLVED` | 409 | Already marked a no-show. |
| `SESSION_CANCELLED` | 409 | BR-06 — a cancelled session can never be attended. |
| `ACTIVE_PACKAGE_NOT_FOUND` | 409 | Nothing to deduct from. Sell a package. |
| `NO_SESSIONS_REMAINING` | 409 | The package is exhausted. Renew. |
| `CONCURRENCY_CONFLICT` | 409 | Two requests raced; this one deducted nothing. |

The last one is the double-tap case: two simultaneous requests produce one success and one 409,
never two deductions. Per the architecture this action is **online-only** — never queue it, and
disable the button when offline.

**A session that has been attended can no longer be cancelled** (409 `SESSION_ALREADY_ATTENDED`
from `POST /sessions/{id}/cancel`). Consumed value is never given back silently. If Calendly
cancels it out of order through a webhook, the session is left Attended and the deduction stands.

### Session position — "Session 7 of 12"

`GET /api/v1/sessions/{id}/package-progress` — the Admin Session Details header. Deliberately a
separate endpoint rather than a field added to `GET /sessions/{id}`, so the Phase 5 session shape
the app already reads does not change.

`sessionNumber` is the session's own position once attended, and the position it *would* take if
it has not been resolved yet — which is what the screen wants to show before the coach taps Mark
as Attended. It is **null** when no position exists to state: a cancelled session, or a short
observation that will never consume one. 404 `PACKAGE_NOT_FOUND` when the athlete has no package,
which is a normal state.

### Observations

`POST /api/v1/sessions/observations` — Admin only. The one kind of session this API creates
itself. Observations are arranged in person and never appear on a Calendly booking page, so the
coach records one directly (architecture A-03). Everything else still comes from Calendly
and cannot be created here.

It is created `Scheduled` and deducts nothing yet — a booking never deducts (BR-04) — then marked
attended like any other session, at which point BR-07 decides. `startUtc` and `endUtc` must both
be UTC and in order and may not span more than a day. `athleteProfileId` is the **profile** id.

> Phase 6E added the required `deductSession` field to this request and
> `observationDeductsSession` to the response, and confirmed that the dates may be in the future.

### Session notes

`GET`, `POST` `/api/v1/sessions/{sessionId}/notes`, and `PUT`, `DELETE`
`/api/v1/sessions/{sessionId}/notes/{noteId}`. **Admin only** — the UI/UX document places these on
Session Details (Admin View), and nothing in it shows a coach's session notes to the athlete.
Opening them up later is additive; having shown them by mistake is not undoable.

A session holds **many** notes rather than one editable block, because the screen offers add as
well as edit and a record that can only be overwritten loses what was written last time. Editing
leaves `createdAtUtc` where it is so the history keeps its order, and moves `updatedAtUtc`. Notes
can be added to a session in any status — they are usually written up afterwards.

### What changed in existing shapes

Two additive changes, both to things the app already reads:

- **`SessionStatus` gained `Attended` and `NoShow`**, and is now `Scheduled | Attended | Cancelled
  | NoShow` — all four the specification requires (architecture C-03). Any client that switches on
  session status needs arms for the two new values.
- **`ApiProblemDetails.errorCode` gained** `ACTIVE_PACKAGE_EXISTS`, `ACTIVE_PACKAGE_NOT_FOUND`,
  `NO_SESSIONS_REMAINING`, `PACKAGE_ALREADY_CLOSED`, `PACKAGE_NOT_ACTIVE`, `PACKAGE_NOT_FOUND`,
  `SESSION_ALREADY_ATTENDED`, `SESSION_ALREADY_RESOLVED`, `SESSION_CANCELLED`,
  `SESSION_NOTE_NOT_FOUND` and `OBSERVATION_RANGE_INVALID`.

`PACKAGE_NOT_FOUND` is a package somebody bought; `PACKAGE_OPTION_NOT_FOUND` is an entry in the
catalogue. They are different screens and the codes are kept apart on purpose.

### Configuration

`Features__NoShowDeducts` remains in configuration as a possible future/default preference, but
the attendance endpoint no longer reads it. Mobile must send the coach's explicit
`deductSession` choice for each no-show.

---

## Phase 5 — Scheduling, Calendly and sessions

Booking runs on Calendly. This API owns the athlete's side of it: which session types can be
booked, which times are free, and the sessions that came out of it. The first two are asked of
Calendly live on every call, so nothing is served stale; the sessions themselves are stored here
and kept in step by webhooks and a background reconciliation.

### Every Phase 5 response now has a schema

These endpoints shipped with their successful responses described as `OK` and nothing more,
which left the app to guess the payload. Each one now names a type:

| Endpoint | Success | Body |
|---|---|---|
| `GET /api/v1/scheduling/session-types` | 200 | `BookableSessionType[]` |
| `GET /api/v1/scheduling/session-types/{eventTypeId}/availability` | 200 | `AvailableSlot[]` |
| `POST /api/v1/scheduling/bookings` | 201 | `SessionResponse` |
| `POST /api/v1/scheduling/refresh` | 202 | *empty — deliberately* |
| `GET /api/v1/sessions` | 200 | `SessionPage` |
| `GET /api/v1/sessions/upcoming` | 200 | `SessionPage` |
| `GET /api/v1/sessions/{id}` | 200 | `SessionResponse` |
| `POST /api/v1/sessions/{id}/cancel` | 200 | `SessionResponse` |
| `GET /api/v1/sessions/{id}/reschedule` | 200 | `RescheduleUrlResponse` |

Every failure is the same `ApiProblemDetails` in `application/problem+json` the rest of the API
uses, and each endpoint now declares the statuses it can actually produce rather than leaving
them to be discovered.

### `SessionResponse` carries `athleteName`

Added for the Admin schedule and upcoming-session cards, which need to show who a session is
with. `athleteProfileId` alone would have meant a second request per row, or a client-side join
against a list the schedule screen has no reason to have loaded.

**Required and never null**, on every endpoint that returns a session and for both Admin and
Athlete callers — an athlete sees their own name on their own sessions, so one model serves both.

It is the athlete's `fullName`, **falling back to their email address** when that is null. A name
is null until an athlete completes their profile, and a session can exist before that: booking
through this API requires a name, but a booking made on Calendly's own page does not. Rather than
publish a nullable field that is populated in almost every case — the shape most likely to reach
production untested — the API guarantees something renderable and says here what it can be. An
email on a schedule card is the same fallback `AthleteListItem` already leaves to the client,
resolved server-side this time.

The name is read from the account at request time, not stored on the session, so an athlete who
corrects their name sees it corrected on sessions they booked beforehand.

### Availability is asked for a week at a time

`fromUtc` and `toUtc` must be UTC, in the future, in order, and **at most 7 days apart**. Wider
is `400 AVAILABILITY_RANGE_INVALID`.

Seven is Calendly's limit on an availability query, not a preference of ours, which is why the
API refuses rather than clamps: a clamped range would quietly return a week of slots for a month
that was asked for, and the calendar would look empty from the eighth day on. To fill a month,
make four or five calls and cache them — the slot list is a snapshot in any case, since a time
can be taken between reading it and booking it.

### The shapes

| Schema | Fields |
|---|---|
| `BookableSessionType` | `id`, `name`, `durationMinutes`, `deliveryType`, `locations[]` |
| `BookableLocation` | `kind`, `location` (nullable) |
| `AvailableSlot` | `startUtc`, `endUtc` |
| `SessionResponse` | `id`, `athleteProfileId`, `athleteName`, `startUtc`, `endUtc`, `durationMinutes`, `deliveryType`, `status`, `locationOrPlatform`, `meetingUrl`, `rescheduleUrl` |
| `SessionPage` | `items[]`, `nextCursor` |
| `RescheduleUrlResponse` | `url` |

A nullable field is still in the schema's `required` list, as everywhere else in this contract:
the key is always present, and the value may be `null`. The client handles a null, never a
missing key.

`deliveryType` is `Online | FaceToFace | Observation`; `status` is `Scheduled | Cancelled`.
`meetingUrl` is filled in for an online session and null otherwise, `locationOrPlatform` is
whatever Calendly recorded, and `rescheduleUrl` is the same link `GET /sessions/{id}/reschedule`
returns.

`id` on `BookableSessionType` is the Calendly event type's trailing identifier, not a database
id. It is what `/availability` and `POST /bookings` take, and it changes if the event type is
renamed in a way that changes its slug.

### `GET /sessions/{id}/reschedule` returns a named object

It was returning an anonymous `{ "url": ... }`, which no contract could name. It is now
`RescheduleUrlResponse`. **The JSON is byte-for-byte what it was** — one `url` property — but
there is now a schema to generate a model from. It stays an object rather than a bare string so
a second field can be added later without breaking the client.

### Booking: `Idempotency-Key` is a declared parameter

The header was read by the endpoint without appearing in the contract. It is now part of the
operation: `in: header`, `required: true`, `maxLength: 100`, which is exactly what the handler
enforces. Missing, blank or over-long is `400 IDEMPOTENCY_KEY_REQUIRED`.

The key is remembered per athlete. Replaying it returns the session that key already created
rather than booking a second one; while the first attempt is still in flight the replay is
`409 BOOKING_IN_PROGRESS` with `retryAfterSeconds`. Generate one key per booking attempt and
keep it across retries — a new key per retry defeats the whole mechanism.

`locationKind` and `location` remain optional on `BookSessionRequest`, and the record now
declares them with defaults so a regeneration keeps them that way instead of silently promoting
them into `required`. Whether a location is needed at all is a fact about the Calendly event
type, not something the schema can state: send `locationKind` when `locations` has more than one
entry, and expect `400 LOCATION_REQUIRED` or `400 LOCATION_INVALID` to say so if it is wrong.

### `POST /scheduling/refresh` is 202 with an empty body

Admin-only, and an operational escape hatch for a missed webhook rather than something the
athlete app calls. It queues background work, so there is nothing for the response to say and
no model for the client to write: **202 means queued, not done.** Re-read `/sessions` afterwards
to see the result.

### Paging `/sessions`

Ordered by start time, earliest first. `limit` is clamped to 1–100 and `0` means 30 (10 on
`/upcoming`). When `nextCursor` is non-null there is at least one more session — pass it back
unchanged as `cursor` and page until it is null, rather than stopping on a short page.

An athlete sees only their own sessions and `athleteProfileId` is ignored for them; an Admin
sees the coach's sessions and can narrow to one athlete with it. An athlete with no profile gets
an empty page, not an error. `/sessions/upcoming` is exactly `/sessions` with `fromUtc` set to
now and `status` set to `Scheduled`.

### Cancelling returns the session

`POST /sessions/{id}/cancel` cancels in Calendly first and only then here, so the two cannot
disagree: if Calendly refuses, the session is left scheduled and the call is `503` with nothing
changed. On success the updated session comes back with `status: "Cancelled"`, so the client can
replace its copy from the response without re-reading. Cancelling an already-cancelled session
succeeds and returns it unchanged, which makes a repeated tap safe.

### Error codes added

| Code | Status | Meaning |
|---|---|---|
| `AVAILABILITY_RANGE_INVALID` | 400 | Range is not UTC, not in the future, out of order, or spans more than 7 days |
| `TIME_ZONE_INVALID` | 400 | `timeZone` is not a recognised IANA name |
| `LOCATION_REQUIRED` | 400 | The session type needs a location choice and none was sent |
| `LOCATION_INVALID` | 400 | `locationKind` is not one this session type offers |
| `IDEMPOTENCY_KEY_REQUIRED` | 400 | Header missing, blank, or over 100 characters |
| `EVENT_TYPE_INVALID` | 404 | Unknown or unmapped `eventTypeId` |
| `SESSION_NOT_FOUND` | 404 | No such session, **or it belongs to another athlete** |
| `SLOT_UNAVAILABLE` | 409 | The time is no longer free, or was never a bookable start |
| `BOOKING_IN_PROGRESS` | 409 | The same key is still being processed; carries `retryAfterSeconds` |
| `CALENDLY_UNAVAILABLE` | 503 | Calendly is not configured or is not answering |
| `CALENDLY_RATE_LIMITED` | 503 | Calendly rate-limited us; carries `retryAfterSeconds` |
| `CALENDLY_SIGNATURE_INVALID` | 401 | Webhook endpoint only; never reaches the app |

All of these were already being returned; none of them were in `errorCode` in the contract, so a
generated client had no case for them. `DUPLICATE_BOOKING` is also in the list but is not
returned by any endpoint today — treat it as reserved.

A 503 from any of these is transient. An empty session-type list because Calendly is down must
not be shown as "no sessions available"; that condition is the 503, not an empty array.

### Enums now carry `type: string`

`UserRole`, `UserStatus`, `InvitationStatus`, `AthleteStatusFilter` and the new `DeliveryType`
and `SessionStatus` were emitted as a list of values with no `type`, purely because none of them
happened to be used nullably anywhere — `Gender` and `AthleteListSort`, which are, already said
`type: string`. Every enum in this API is serialised by name, so all of them say so now. Additive
only: no value changed.

### Known gaps

- **`limit` is a required query parameter** on `/sessions` and `/sessions/upcoming`. Send it
  explicitly; `0` selects the default rather than being rejected.
- **`nextCursor` is a start time, compared strictly.** Two sessions with the identical start
  time can fall either side of a page boundary and one be skipped. Not reachable with one
  athlete's own sessions; possible on an Admin's coach-wide list.
- **`packageId` is not exposed.** A session is stored with the package it belongs to, but
  nothing in `SessionResponse` reports it — remaining-session counting is later payment work.
- **`POST /api/v1/webhooks/calendly` is Calendly-facing.** It is in the contract because it is a
  route, not because the app should ever call it.
- **A change made inside Calendly can take up to 15 minutes to show here.** Webhooks are a paid
  Calendly feature (Standard and above); until the account is on one, `Calendly:WebhookSigningKeys`
  is empty, nothing calls the webhook route, and the background reconciliation sweep is the only
  thing that notices a reschedule or cancellation made on Calendly's own pages. Anything done
  through *this* API — booking, cancelling — is immediate and comes back in the response. This
  affects freshness, not correctness: re-read the session after sending the athlete to
  `rescheduleUrl` rather than assuming the new time is already stored.

---

## Phase 4 — Package options, loyalty and custom pricing

The catalogue only. **Purchasing, InstaPay, pending purchases, payment confirmation, package
activation, remaining-session tracking and purchase history are all excluded** and remain part
of the later payment work, as specified.

> **This supersedes the current spec documents, which have not been updated yet.**
> `product-specification.md` §4.5, `software-architecture.md` §14.3 and `development-roadmap.md`
> Phase 4 all describe Phase 4 as the *purchased* package — one active package per athlete,
> BR-03, remaining sessions. That model is not gone; it has moved to the later phase, and none
> of it is implemented here. Until those documents are amended they describe a Phase 4 the API
> does not have.

### Money is an integer count of piastres

Every price field ends in `Minor` and is a **64-bit integer number of piastres**, 100 to the
Egyptian pound. `defaultPriceMinor: 400000` is 4,000.00 EGP.

This was the delegated decision, and it is deliberate. A decimal price serialised as a JSON
number is parsed into a Dart `double`, and doubles cannot represent most decimal fractions
exactly. On one price the error is invisible; it shows up the first time prices are summed.
Dart's `int` is exact 64-bit, so an integer of piastres has no such failure mode anywhere along
the chain — C#, Postgres, JSON, Dart.

To display: `priceMinor / 100` with two decimal places. Never do arithmetic on the divided value.

`currency` is returned beside every price and is always `"EGP"`. It is there so the client never
assumes, and so a second currency later is a value change rather than a contract change.

### The 15% loyalty rounding rule

**Price × 0.85, rounded to the nearest tenth of a pound (10 piastres), halves away from zero.**

Fifteen percent of an arbitrary price lands on fractions of a piastre — 999.99 becomes 849.9915 —
and a catalogue full of prices like that reads as a bug rather than a discount. Rounding to a
tenth keeps every loyalty price something a person would write down.

| Default | ×0.85 | Charged |
|---|---|---|
| 4,000.00 | 3,400.00 | **3,400.00** |
| 999.99 | 849.9915 | **850.00** |
| 33.33 | 28.3305 | **28.30** |
| 1.00 | 0.85 | **0.90** (a midpoint, so away from zero) |

Two things this rule does **not** do:

- **Default prices and custom overrides are never rounded.** They are numbers a person chose,
  and rounding a deliberate 1,234.56 to 1,234.60 would be the API overruling the coach. Only the
  *computed* loyalty price is rounded.
- **A discount can never exceed the original price.** Rounding to the nearest tenth rounds up as
  often as down, and below about a pound that could land above the undiscounted price — 0.06
  would "discount" to 0.10. The result is clamped. No coaching package costs 6 piastres; the
  guard exists so the rule cannot misbehave rather than because it was likely to.

### Effective-price precedence

Exactly as specified, and calculated **server-side only**:

1. Athlete/package custom price
2. 15% loyalty discount
3. Package default price

**A custom price is not discounted again for a loyal athlete.** It is an agreed price for that
athlete, not a starting point; compounding the two would make the number the coach typed not the
number the athlete pays. A custom price of **0 is a real override**, not an absent one — a test
pins this, because `if (price)` in almost any language would fall through to the default.

### Admin endpoints

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/api/v1/package-options` | Active options |
| `GET` | `/api/v1/package-options?archived=true` | Archived options |
| `GET` | `/api/v1/package-options/{id}` | One option |
| `POST` | `/api/v1/package-options` | Create |
| `PUT` | `/api/v1/package-options/{id}` | Edit |
| `POST` | `/api/v1/package-options/{id}/archive` | Archive |
| `POST` | `/api/v1/package-options/{id}/restore` | Restore |
| `PUT` | `/api/v1/athletes/{athleteId}/loyalty` | Mark or unmark loyal |
| `GET` | `/api/v1/athletes/{athleteId}/custom-prices` | This athlete's overrides |
| `PUT` | `/api/v1/athletes/{athleteId}/custom-prices/{packageOptionId}` | Set an override |
| `DELETE` | `/api/v1/athletes/{athleteId}/custom-prices/{packageOptionId}` | Remove an override |
| `GET` | `/api/v1/athletes/{athleteId}/catalogue` | Preview what this athlete will pay |

The catalogue preview is there so the coach can check a price **without the client reproducing
the precedence rule**.

### Athlete endpoint

`GET /api/v1/catalogue` — athlete-only, always the caller's own, from the token.

Each item: `id`, `name`, `sessions`, `features` (ordered), `priceMinor`, `currency`. Archived
options are excluded. Ordered cheapest first.

`priceMinor` is the **final** price. There is deliberately **no** `defaultPriceMinor`, no
`isLoyal`, and no field saying which rule applied — a test asserts their absence. A "was 4,000"
the athlete never agreed to would be an invention, and revealing that a discount applied invites
"why not me?" between athletes.

### Validation

| Field | Rule |
|---|---|
| `name` | Required, trimmed, ≤100 chars, **case-insensitively unique across the whole catalogue** |
| `sessions` | Whole number, 1–1000 |
| `defaultPriceMinor` | Integer ≥ 0, ≤ 1,000,000,000 piastres (10,000,000 EGP) |
| `features` | 1–10 entries, each non-blank and ≤100 chars, **order preserved** |

Order is stored explicitly, so the order sent is the order stored and returned — not sorted, not
whatever order the database returns rows in.

**These limits are now in `openapi.yaml` itself** — `maxLength`, `minimum`, `maximum`, `minItems`,
`maxItems`, including `maxLength` on each feature string — so a generated client can reject a bad
value without a round trip, rather than the bounds living only in prose.

### Every pricing endpoint 404s on an unknown athlete

`GET /athletes/{id}/custom-prices`, `GET /athletes/{id}/catalogue`, both `custom-prices/{optionId}`
methods and `PUT /athletes/{id}/loyalty` all return **404 `ATHLETE_NOT_FOUND`** for an athlete id
that is unknown or belongs to another coach. The list endpoints previously returned an empty
list, which is wrong: **an empty list is a real answer** — most athletes have no overrides, and a
coach with no package options has an empty catalogue — so a bad id was indistinguishable from a
screen that merely looks empty.

Setting and removing a custom price also verify the athlete before writing anything. That check
was missing entirely: an override could be attached to an athlete id belonging to another coach.
Low impact with one coach, but it was a real hole.

**Uniqueness spans archived options too.** Archiving does not free a name for reuse — that was
my earlier call and it was wrong, because it allowed exactly the sequence the review found:
reuse an archived name, restore the archived option, end up with two active packages called the
same thing. Enforced by a unique index on `(CoachId, lower(Name))`, so it holds even when two
Admin devices race.

A consequence worth having: **restore can no longer fail on a name collision**, because nothing
can have taken the name while the option was archived. The coach can always recover an option.

### Archive behaviour

Options are **never deleted**. Archiving hides an option from the athlete catalogue, leaves it
visible to the Admin under `archived=true`, and touches nothing an athlete has already bought.
Archived options **cannot be edited** until restored — `409 PACKAGE_OPTION_ARCHIVED`.

Restore always succeeds on a name basis — see the uniqueness rule above — so the only way it
fails is `PACKAGE_OPTION_NOT_ARCHIVED` or a stale `version`.

### Concurrency

Every option carries a `version`, an integer that increases on every successful change. Send the
version you last read on edit, archive and restore. A stale version returns
`409 CONCURRENCY_CONFLICT` rather than silently overwriting — the coach may have the catalogue
open on a phone and a tablet, and without this the second save wins invisibly.

### Error codes

| Code | Status | Meaning |
|---|---|---|
| `PACKAGE_OPTION_NOT_FOUND` | 404 | No such option, **or it belongs to another coach** |
| `PACKAGE_NAME_CONFLICT` | 409 | Another active option has that name |
| `PACKAGE_OPTION_ARCHIVED` | 409 | Editing or re-archiving an archived option |
| `PACKAGE_OPTION_NOT_ARCHIVED` | 409 | Restoring one that is not archived |
| `CONCURRENCY_CONFLICT` | 409 | Stale `version` |
| `CUSTOM_PRICE_NOT_FOUND` | 404 | Removing an override that does not exist |

**Three suggested codes were deliberately not adopted**, since the invitation was to publish
authoritative names:

- `PACKAGE_OPTION_VALIDATION_FAILED` and `CUSTOM_PRICE_INVALID` → both are **`VALIDATION_FAILED`**,
  which every endpoint already returns with per-field detail in `errors`. Two names for one
  condition is how clients end up handling only one of them.
- `PACKAGE_OPTION_CONFLICT` → **`CONCURRENCY_CONFLICT`**, which is not package-specific. Sessions
  will raise the identical condition later, and one code per entity multiplies without telling
  the client anything new.

`PACKAGE_OPTION_NOT_ARCHIVED` was added; restore needed a distinct failure.

### Athlete list and profile

`AthleteListItem` and `AthleteDetail` both gain **`isLoyal`**. Loyalty is athlete-level, and
marking it is idempotent — marking an already-loyal athlete loyal does not reset how long they
have been loyal.

### Authorization

Every Admin endpoint is `AdminOnly`; an athlete reaching one gets **403**. A resource belonging
to another coach is **404, not 403**, so the API never confirms that an id it will not serve
exists. `GET /api/v1/catalogue` is athlete-only and always scoped to the token.

### Not decided here

`sport` on the athlete profile is still required free text — unchanged. Documentation updates to
`product-specification.md`, `ui-ux-design-decisions.md`, `software-architecture.md` and
`development-roadmap.md` are still outstanding, and the recommendation to wait for the
loyalty/custom-pricing UI before writing them stands.

---

## Phase 3.1 — Password reset rate limiting

**Not a shape change.** `POST /auth/forgot-password` still returns `200` on the happy path with
no body. It can now also return **`429`**, which it could not before, so a client that treats
any non-2xx as a generic failure will show the wrong message.

### There was no rate limiting on this endpoint before now

Confirmed by inspection: `/invitations/validate` was the only rate-limited route in the API.
`forgot-password` was open, which made it a free mail-bomb against any known address. The
architecture (section 12.5) had specified a limit; it had simply never been implemented.

### The limits

| Axis | Limit | Window | Configurable via |
|---|---|---|---|
| Per email address | **3** | 1 hour, fixed | `RateLimits:PasswordResetPerEmailPerHour` |
| Per IP address | **10** | 1 hour, fixed | `RateLimits:PasswordResetPerIpPerHour` |

**Both apply.** Whichever trips first returns the 429. The per-email limit stops one address
being mail-bombed; the per-IP limit catches the attack per-email cannot see — one machine
walking a list of addresses, three requests each, never tripping any single address's counter.

The per-email figure is the architecture's. **The per-IP figure is not in any source document** —
it was chosen here and is open to revision. Ten an hour is far more than a household or a small
office needs, since forgetting a password is rare, while a list-walking script hits it at once.

The email is normalised before counting — trimmed and lower-cased — so `A@b.com`, `a@b.com` and
`  a@b.com  ` share one allowance rather than getting three.

Windows are **fixed, not sliding**: the allowance resets at the top of the hour-long window
rather than rolling. `retryAfterSeconds` always reports the true remaining time.

### The 429 response

Identical in shape to every other error in the API:

```json
{
  "type": "https://tools.ietf.org/html/rfc6585#section-4",
  "title": "Too many password reset requests for this address. Try again later.",
  "status": 429,
  "errorCode": "TOO_MANY_REQUESTS",
  "correlationId": "0HN7...",
  "retryAfterSeconds": 3542
}
```

- **`errorCode`** is `TOO_MANY_REQUESTS`, already in the error-code enum.
- **`retryAfterSeconds`** is in the body, and the **`Retry-After`** header carries the same
  number of seconds. A test asserts the two agree, so honour either.
- Both can be **up to 3600**. Render minutes, not seconds — "try again in 59 minutes", not
  "try again in 3542 seconds".
- `title` differs slightly between the per-email and per-IP limits. Branch on `errorCode`, never
  on the title.

### Account-enumeration protection is preserved, deliberately

This was the delicate part. **The per-email counter is keyed on the address that was submitted,
before any database lookup**, so a 429 arrives on the fourth request whether or not an account
exists. Counting only real accounts would have made the 429 mean *"this address is registered"* —
turning the very feature meant to prevent enumeration into the oracle it was designed to avoid.

A test asserts that a registered address and an unknown one return byte-identical 429 bodies,
apart from the per-request `correlationId`.

**So on mobile, treat 429 exactly like 200:** *"If that address is registered, we have sent a
link."* Never surface anything that distinguishes them, and never show "no account found".

### The trade-off, stated plainly

Per-email limiting means someone can deliberately spend a victim's three attempts and stop them
resetting their password for the rest of the hour. That is inherent to per-email limiting, not a
flaw in this implementation, and the architecture asks for it — the alternative is letting one
address be mail-bombed indefinitely. The window is short. Worth knowing it exists.

### Note for mobile

The client-side 60-second cooldown is still worth keeping — it gives immediate feedback without
a round trip. It is now a UX affordance rather than the enforcement, which is the right split.
The two do not need to agree: 60 seconds client-side and 3-per-hour server-side simply means a
user tapping every 61 seconds is stopped by the server on the fourth attempt.

---

## Phase 3 — Onboarding alignment

All six points from the mobile review, the removal of `termsAccepted`, and `email` on the
athlete list. **Six breaking changes.**

### Breaking · `POST /auth/register` no longer takes `fullName`

Registration establishes authentication and nothing else. The field is gone from
`RegisterRequest`. Sending it anyway is harmless — unknown properties are ignored — but it is
not stored, so nothing is silently kept.

On the Google path the account's display name is still kept as a **prefill**, so Complete
Profile can show it pre-filled for the athlete to confirm. The password path has no name to
offer and does not ask for one.

### Breaking · `fullName` is nullable until the profile is completed

Nullable in `UserSummary` (inside every `AuthResponse`), in `CurrentUserResponse`
(`GET /auth/me`), and in `AthleteListItem` and `AthleteDetail` (the coach's list and detail).

**The invariant, which the backend guarantees:**

> whenever `profileCompleted` is `true`, `fullName` is non-null and non-blank.

It is enforced in the domain, not by the endpoint: `User.MarkProfileCompleted` refuses to run
without a name, so no future code path can produce a completed profile without one. Unit tests
cover the guard directly. The app may treat the pair as an invariant and skip re-checking.

The field is **always present** in the JSON, carrying `null` — never omitted.

Two consequences for the coach's screens, both deliberate:

- An athlete who has registered but not completed their profile **still appears** in
  `GET /athletes` with `fullName: null`. Show the email until a name exists.
- **Search now also matches the email**, so such an athlete is findable. Name-sorted lists put
  unnamed athletes **last**, the same way `sort=Sport` puts athletes with no sport last.

### Breaking · `POST /athletes/me/profile` requires all four fields

`fullName`, `dateOfBirth`, `gender` and `sport` are all required in `CompleteProfileRequest` and
enforced server-side. Anything missing is `400 VALIDATION_FAILED`, and the profile stays
incomplete — there is no partial save.

`dateOfBirth` must be in the past and within the last 120 years.

### Breaking · `gender` is an enum

`Gender`, with exactly two values: **`Female`** and **`Male`**. Anything else is
`400 VALIDATION_FAILED`.

Values are read **case-insensitively** (`"female"` is accepted) and always **written
canonically** (`"Female"`), so responses never carry two spellings. Stored as the name, never an
ordinal, so reordering the enum can never remap existing rows.

It is nullable everywhere it is *read* — an athlete who has not completed their profile has no
gender — and required in the request that sets it.

### Confirmed · no photo field

`CompleteProfileRequest` has no photo field and will not gain one before phase 13, which brings
file storage. Initials as the fallback is right.
*(Still true after phase 12. The request gained `phone`; it did not gain a photo.)*

### Confirmed · invitation validation is **10 per hour per IP**

The architecture (section 12.5) is the source of truth and says per **hour**; the implementation
had drifted to per minute. The implementation now matches the architecture.

`429 TOO_MANY_REQUESTS` still carries `retryAfterSeconds` in the body and a `Retry-After`
header, both in seconds. With an hour-long window those values are now up to `3600`, so a
countdown UI should render minutes, not seconds.

> **Worth a decision before launch.** Ten attempts an hour is generous for an athlete typing one
> code out of an email, but the window is per IP, so everyone behind one office or campus NAT
> shares the budget. If that turns out to bite, the limit is configurable per environment via
> `RateLimits:InvitationValidationPerHour` — no code change.

### Breaking · `termsAccepted` removed from `POST /auth/register`

The field is gone from `RegisterRequest`, and **`TERMS_NOT_ACCEPTED` is removed from the
error-code enum**. Sending `termsAccepted` is now ignored rather than validated. Registration
can no longer fail for this reason.

**This supersedes the phase 1.2 rule** that `termsAccepted` must be true, and it also
supersedes `software-architecture.md` §891 ("Both methods require acceptance of the Terms of
Service and Privacy Policy"), its registration sequence diagram in §876, and
`ui-ux-design-decisions.md` §809. Those documents now describe a requirement the API does not
enforce, and should be amended so the spec and the contract agree.

**Decided by the client:** the app will ship with no Terms of Service and no Privacy Policy, so
there is nothing to accept and no consent to record.

> **Open, and not a backend concern:** the Apple App Store and Google Play both require a
> privacy policy URL at submission for any app that collects personal data. This one collects
> email, full name, date of birth and gender. Nothing in the API blocks release; the requirement
> lands at store submission and is noted here only so it is not a surprise then.
> `product-specification.md` §978 and §1093 also still assume a policy exists before launch.

### Search now matches email as well

`GET /athletes?search=` matches **full name, email or sport**. Email was added because an
athlete who has registered but not completed their profile has no name, and would otherwise be
unfindable in the coach's own list. This supersedes the phase 2 table, which says "full name or
sport".

### Breaking · `AthleteListItem` gains `email`

Non-nullable, always present. The agreed behaviour is that a row with `fullName: null` shows the
athlete's email instead — but the list response had no email to show, so the rule could not
actually be implemented. Added, and a test now asserts every row carries one.

`AthleteDetail` already had it; this only closes the gap on the list.

### Invitation code format

Asked and answered, because the assumption in the mobile review was wrong in both halves:

- **Ten characters, not six.** Alphabet `ABCDEFGHJKMNPQRSTWXYZ23456789` — 29 symbols, no `O`,
  `I`, `L`, `U` or `V`, because those are misread when retyped from an email.
- **Emailed formatted five-dash-five**, for example `MRPZB-AXZYY`.
- **`/invitations/validate` accepts either form.** The code is normalised before lookup: every
  non-alphanumeric character is stripped and the rest upper-cased. `MRPZB-AXZYY`, `MRPZBAXZYY`,
  `mrpzb-axzyy` and `mrpzb axzyy` all resolve to the same invitation.

So a six-box code input will not work — it needs ten characters, and it can accept the dash or
not, as suits the design. The endpoint description in the contract now states all of this.

### Decisions closed

| Question | Decision |
|---|---|
| Should `sport` become an enum? | **No.** Required free text for v1 — the mobile UI already takes text entry. Revisit only if a fixed list is agreed with the client. |
| Admin athlete-edit endpoint? | **Deferred.** Outside phase 3. Athletes still edit their own profile by re-posting `POST /athletes/me/profile`. |
| Hide athletes with incomplete profiles from the coach's list? | **No, keep them visible** with `fullName: null`. Mobile shows the email instead. The coach invited them and needs to see they have not finished. |

### Note on the path

The contract lives at **`contract/openapi.yaml`**, singular — not `contracts/`.

---

## Phase 2 — Athlete management (Admin)

**One breaking change**, then additions.

### Breaking

`UserSummary` gains **`athleteListSort`** (nullable). It appears inside `AuthResponse` on every
authentication response, and on `GET /auth/me`. Null for athletes, and null for a coach who has
not chosen a sort.

### Added

| Method | Path | Auth | Purpose |
|---|---|---|---|
| `GET` | `/api/v1/athletes` | **Admin** | Athlete list — search, filter, sort, page |
| `GET` | `/api/v1/athletes/{id}` | **Admin** | One athlete, read-only |
| `POST` | `/api/v1/athletes/{id}/pause` | **Admin** | Suspend access |
| `POST` | `/api/v1/athletes/{id}/reactivate` | **Admin** | Restore access |
| `PUT` | `/api/v1/auth/me/preferences` | bearer | Save the athlete-list sort |

### The list

Query parameters, all optional, each with a documented default in the contract:

| Parameter | Values | Default |
|---|---|---|
| `search` | free text — matches **full name or sport** | none |
| `status` | `All` \| `Active` \| `Paused` | `All` |
| `sort` | `NameAsc` \| `NameDesc` \| `Sport` \| `NewestFirst` \| `OldestFirst` | `NameAsc` |
| `page` | 1-based | `1` |
| `pageSize` | 1–100 | `20` |

> **Superseded by phase 3:** `search` also matches **email**, so an athlete who has not
> completed their profile — and therefore has no name — is still findable. The table is left as
> written, to keep the record of what phase 2 actually shipped.

- **Search is trimmed, case-insensitive, and matches any part of the value.** `%` and `_` are
  matched literally, so a search for `%` finds nothing rather than everything.
- **`page` and `pageSize` are clamped, not rejected.** `pageSize=5000` returns 100;
  `page=0` returns page 1. No 400 for out-of-range paging.
- **`sort=Sport` places athletes with no sport last**, and every sort breaks ties on id, so a row
  cannot swap pages between requests and appear twice or vanish.
- **Paused athletes always appear.** Pausing hides an athlete from themselves, never from
  their coach — filter with `status` to exclude them.

Response is `PagedResultOfAthleteListItem`: `items`, `page`, `pageSize`, `totalCount`,
`totalPages`, `hasNextPage`, `hasPreviousPage`.

### `status` is account status, not package status

`Active`/`Paused` here means **whether the athlete can sign in**. It is *not* the
Active/Inactive filter in the product specification, which means "has an active package" and is
derived from package data. That arrives in phase 4 as a **separate** parameter. Merging them
would make a paused athlete and an athlete between packages indistinguishable.

Sessions remaining and "no active package" are likewise phase 4 and absent from `AthleteListItem`.

### Pause and reactivate

- **Pause** sets status to `Paused` and **revokes every refresh token** the athlete holds. Their
  current access token stays cryptographically valid for its remaining minutes, but each request
  re-checks status, so the next call returns `403 ACCOUNT_PAUSED`. Login returns the same.
- **Reactivate** sets status back to `Active` and **issues no tokens** — the athlete signs in
  again. Tokens revoked at pause stay revoked.
- **Both are idempotent.** Pausing an already-paused athlete succeeds and changes nothing, so a
  retry after a dropped connection is safe.
- Both return `AthleteStatusResponse` (`id`, `status`), so a list row can update without a refetch.

### Not found, not forbidden

An unknown id, **another coach's athlete**, a deleted athlete, and the Admin's own id all return
`404 ATHLETE_NOT_FOUND`. A 403 would confirm the record exists.

### Sort preference

Stored server-side in `Users.UiPreferences`, so it survives a restart and follows the coach to
another device. `PUT /api/v1/auth/me/preferences` with `{"athleteListSort":"NewestFirst"}` saves
it; the value comes back on **every authentication response and on `/auth/me`**, so the app never
needs an extra call to apply it.

An unrecognised enum value now returns **`400 VALIDATION_FAILED`**. It previously returned 500 —
a malformed body is the caller's fault, and that applies to every endpoint, not only this one.

### Error codes added

| `errorCode` | Status | Meaning |
|---|---|---|
| `ATHLETE_NOT_FOUND` | 404 | Unknown, foreign, or deleted athlete |

### Known gaps

- **`phone` is always null.** The field is in `AthleteDetail` as the specification requires, but
  no screen collects a phone number yet — Complete Profile does not ask for one.
  *(Closed in phase 12: `POST /athletes/me/profile` now takes `phone`, so the athlete's own Edit
  Profile screen collects it. Still optional, so null stays common.)*
- **Device tokens are not revoked on pause.** Only refresh tokens are. The `DeviceTokens` table
  arrives with notifications in phase 10; until then there is nothing to revoke.
- **Profile photo** is absent pending file storage (phase 13).
- **No edit endpoint.** See the note below — this is a deliberate deviation from the product
  specification and needs the client's confirmation.

---

## Phase 1.3 — `profileCompleted` on every authentication response

**Additive.** One new field; nothing was renamed or removed.

`UserSummary` gains **`profileCompleted`** (boolean, required), so it now appears inside
`AuthResponse` from **all four** authentication endpoints:

- `POST /auth/login`
- `POST /auth/google`
- `POST /auth/refresh`
- `POST /auth/register`

**Why:** the app can now route straight from any successful authentication without a
follow-up `GET /auth/me`. It also fixes a real inconsistency — the register endpoint's
documentation promised `profileCompleted: false`, but its response schema had no field
that could carry it.

```jsonc
// POST /auth/login  →  200
{
  "accessToken": "…", "refreshToken": "…",
  "expiresInSeconds": 900, "refreshExpiresInSeconds": 2592000,
  "user": {
    "id": "…", "role": "Athlete", "status": "Active",
    "fullName": "Robin Vale", "email": "robin@example.com",
    "profileCompleted": false        // ← route to Complete Profile, not Home
  }
}
```

`true` for the Admin always — there is no Complete Profile step for that role.

**`GET /auth/me` is unchanged and still the right call for** restoring a stored session on
app start, picking up role or status changed server-side since the token was issued,
detecting a pause mid-session, and `minimumSupportedAppVersion`. The new field removes the
extra request after *login*, not the endpoint.

---

## Phase 1.2 — Invitations, registration, profile completion

**Additive only.** Nothing existing changed shape, so the Increment 3 work already underway
is unaffected.

### The invited-athlete journey

```
Admin: POST /invitations {email}          → code emailed to the athlete, never returned in the response
Athlete: GET /invitations/validate?code=  → {email, expiresAtUtc, registrationToken}
Athlete: POST /auth/register              → account created, invitation redeemed, tokens returned
Athlete: POST /athletes/me/profile        → profileCompleted becomes true
```

| Method | Path | Auth | Purpose |
|---|---|---|---|
| `POST` | `/api/v1/invitations` | **Admin** | Invite an athlete by email |
| `GET` | `/api/v1/invitations` | **Admin** | List invitations, newest first, `?status=` optional |
| `POST` | `/api/v1/invitations/{id}/resend` | **Admin** | Issue a fresh code and email it again |
| `DELETE` | `/api/v1/invitations/{id}` | **Admin** | Revoke a pending invitation |
| `GET` | `/api/v1/invitations/validate` | anonymous | Check a code, get a registration token |
| `POST` | `/api/v1/auth/register` | anonymous | Create the account and redeem the invitation |
| `POST` | `/api/v1/athletes/me/profile` | **Athlete** | Complete or edit the athlete's own profile |

### Behaviour the client must handle

- **Validation does not consume the invitation.** The athlete can validate a code, leave Create
  Account, and come back. The invitation is redeemed only when registration succeeds.
- **The email is already verified.** Only the invited inbox received the code, so Create Account
  shows `email` from the validate response as **read-only**. It cannot be substituted.
- **`registrationToken` is short-lived — 30 minutes** (`registrationTokenExpiresInSeconds`). If
  the athlete takes longer, registration returns `REGISTRATION_TOKEN_INVALID` and they must
  enter the code again. The code itself is not posted to `/auth/register`.
- **Register takes exactly one credential:** `password` (plus `fullName`) **or** `googleIdToken`.
  Both, or neither, is a validation error.
  *(Superseded by phase 3: `fullName` was removed from register.)*
- **Google registration must match the invited address.** A verified Google email different from
  the invitation returns `GOOGLE_EMAIL_MISMATCH`. No password or name is required on that path —
  Google's display name is used as an editable prefill.
- **`termsAccepted` must be true**, or `TERMS_NOT_ACCEPTED`.
  *(Superseded by phase 3: the field and the error code are both removed. The app ships with
  no Terms of Service and no Privacy Policy, so there is nothing to accept.)*
- **Register returns the same token pair as login**, so the athlete is signed in immediately —
  but `profileCompleted` is false. Route to **Complete Profile**, not Home.
- **Resending replaces the code.** The previously emailed code stops working at once.
- **Validate is rate-limited per IP** (10/minute by default). Exceeding it returns
  `429 TOO_MANY_REQUESTS` with `retryAfterSeconds` and a `Retry-After` header.
  *(Superseded by phase 3: the limit is 10 per **hour**, matching the architecture. This entry
  was the drift.)*

### Error codes added

| `errorCode` | Status | Meaning |
|---|---|---|
| `INVITATION_INVALID` | 400 | No such code |
| `INVITATION_EXPIRED` | 400 | Past its expiry (14 days by default) |
| `INVITATION_USED` | 400 | Already redeemed |
| `INVITATION_REVOKED` | 400 | Cancelled by the coach |
| `REGISTRATION_TOKEN_INVALID` | 400 | Registration session expired — re-enter the code |
| `GOOGLE_EMAIL_MISMATCH` | 400 | Google account's email is not the invited address |
| `TERMS_NOT_ACCEPTED` | 400 | `termsAccepted` was false — **removed in phase 3** |
| `EMAIL_ALREADY_REGISTERED` | 409 | An account already exists for that address |
| `PROFILE_ALREADY_COMPLETED` | 409 | Reserved; profile edits are currently allowed |
| `TOO_MANY_REQUESTS` | 429 | Rate limit hit |

Four codes rather than one for invitations, so the Invitation Error screen can show the right
message and the right next action for each case.

### Known gaps

- **Profile photo is not accepted yet.** `POST /athletes/me/profile` takes `fullName`,
  `dateOfBirth`, `gender` and `sport`. Photo upload needs file storage, which is phase 13.
  *(Still open after phase 12, which added `phone` to this request but deliberately not a photo.
  Storage, upload and public serving remain a phase of their own.)*
- **`gender` and `sport` are free strings.** The UI shows a dropdown and a searchable field, but
  no allowed value list exists in any source document. Constraining them later to enums **is a
  contract change** — agree the lists with the client before the mobile screens harden.
  *(Closed in phase 3 for `gender`, now the `Female`/`Male` enum. `sport` is still free text:
  required, but with no agreed list.)* *(Closed for `sport` by the Sports catalogue: the
  profile takes a `sportId` from `GET /sports`.)*

---

## Phase 1.1 — Contract hardening, Google sign-in, change password

**Breaking.** Read this before regenerating the client.

### Breaking changes

| Change | Was | Now |
|---|---|---|
| Current-user path | `GET /api/v1/me` | **`GET /api/v1/auth/me`** (matches architecture §14.1) |
| Logout auth | anonymous | **requires a bearer token** as well as the refresh token in the body (architecture §14.1 marks logout `B`) |
| `UserSummary.role` | free string | **`UserRole` enum** — `Admin` \| `Athlete` |
| `UserSummary` | no status | **`status` added** — `UserStatus`: `Active` \| `Paused` \| `Deleted` |
| Error body | framework `ProblemDetails` | **`ApiProblemDetails`** with `errorCode` and `correlationId` declared |
| Numeric fields | `type: [integer, string]` | **`type: integer`** — the union was a generator artefact; the API only ever wrote numbers |
| Reset link | `https://app.beyondmovement.com/...` | **`beyondmovement://reset-password?token=…`** |

### Added

| Method | Path | Auth | Purpose |
|---|---|---|---|
| `POST` | `/api/v1/auth/google` | anonymous | Google ID-token sign-in |
| `POST` | `/api/v1/auth/change-password` | **bearer** | Change password while signed in |

New response fields:

- `AuthResponse.refreshExpiresInSeconds` — refresh-token lifetime (30 days), alongside the
  existing 15-minute `expiresInSeconds` for the access token.
- `CurrentUserResponse` — the now-documented `200` from `/auth/me`, carrying `id`, `role`,
  `status`, `fullName`, `email`, `coachId`, `profileCompleted` and `minimumSupportedAppVersion`.
- `ApiProblemDetails.retryAfterSeconds` — present on `ACCOUNT_LOCKED`, mirrored in the
  `Retry-After` header, so the app can show a real countdown.
- `ApiProblemDetails.errors` — per-field validation messages, present on `VALIDATION_FAILED`.

### Error codes

Declared as an enum on `ApiProblemDetails.errorCode`, so the generated client gets a checkable
set. Switch on this — never on `title`, which is human-readable text that may change.

| `errorCode` | Status | Meaning |
|---|---|---|
| `VALIDATION_FAILED` | 400 | Request shape rejected; see `errors` for per-field detail |
| `INVALID_CREDENTIALS` | 401 | Wrong password **or** unknown address — deliberately indistinguishable |
| `ACCOUNT_LOCKED` | 423 | Five failed attempts; see `retryAfterSeconds` |
| `ACCOUNT_PAUSED` | 403 | Paused account. Can arrive on *any* authenticated request |
| `INVALID_TOKEN` | 401 | The access token no longer maps to a live user |
| `INVALID_REFRESH_TOKEN` | 401 | Expired, revoked, or replayed. Sign the user out |
| `INVALID_RESET_TOKEN` | 400 | Reset link expired or already used |
| `INVALID_GOOGLE_TOKEN` | 401 | Google ID token failed verification, or its email is unverified |
| `INVITATION_REQUIRED` | 403 | Google sign-in with no matching account. **Not** a registration path |
| `PASSWORD_NOT_SET` | 400 | Google-only account has no password to change |

### Behaviour the client must handle

- **Refresh rotation is single-use.** Each refresh returns a *new* refresh token; store it and
  discard the old one. Replaying a spent token revokes the entire family, so a client that
  retries with a stale token logs the user out for real.
- **`ACCOUNT_PAUSED` can appear mid-session.** An access token stays cryptographically valid for
  its full 15 minutes after an admin pauses the account, so the server re-checks status on every
  authenticated request. Now explicitly documented as a `403` on login, refresh and `/auth/me`.
- **`profileCompleted: false` means route to Complete Profile, not Home.** An athlete who has
  created an account but not finished the profile step comes back this way.
- **Google sign-in never registers.** Unknown Google account with no matching user →
  `403 INVITATION_REQUIRED` (BR-01). If a password account exists with the same *verified*
  Google email, the Google identity is linked to it and tokens are returned.
- **Change-password revokes every refresh token,** including the calling device's. The app must
  sign in again afterwards.
- **`/auth/forgot-password` always returns 200**, whether or not the address exists. Never show
  "no account found".
- **Password rule:** minimum 8 characters, rejected if on a common-password list. No composition
  rules (architecture §7.2).

### Password reset deep link

The email contains:

```
beyondmovement://reset-password?token=<url-encoded token>
```

The token is **URL-encoded** in the link — decode it before posting to `/auth/reset-password`.
It is **single-use** and expires after **one hour**. A used, unknown, or expired token returns
`400 INVALID_RESET_TOKEN`. On success every refresh token for that user is revoked.

Configured server-side via `App:PasswordResetUrlTemplate`, so switching to an HTTPS App Link
later is a configuration change, not a contract change.

### Not yet in the contract

Invitations (`POST /invitations`, `GET /invitations/validate`), `POST /auth/register`, and
athlete profile completion arrive next. There is no registration endpoint by design (BR-01) —
accounts are created by invitation only, and Google sign-in does not bypass that.

---

## Phase 1 — Authentication & Access

**Added — the first published endpoints.**

| Method | Path | Auth | Purpose |
|---|---|---|---|
| `POST` | `/api/v1/auth/login` | anonymous | Email + password to an access token and a refresh token |
| `POST` | `/api/v1/auth/refresh` | anonymous | Rotate a refresh token for a new pair |
| `POST` | `/api/v1/auth/logout` | anonymous | Revoke the presented refresh token |
| `POST` | `/api/v1/auth/forgot-password` | anonymous | Request a reset link |
| `POST` | `/api/v1/auth/reset-password` | anonymous | Set a new password using a reset token |
| `GET` | `/api/v1/me` | bearer | The caller's identity, read from the token |
| `GET` | `/api/v1/ping` | anonymous | Liveness check |

**Security scheme:** `bearerAuth` (HTTP bearer, JWT). Send the `accessToken` from
`/auth/login` as `Authorization: Bearer <token>`. Access tokens last 15 minutes;
refresh tokens last 30 days.
# Phase 5 — Scheduling & Calendly

Added the backend-first native Calendly scheduling contract:

| Method | Path | Auth | Purpose |
|---|---|---|---|
| `GET` | `/api/v1/scheduling/session-types` | Athlete | Explicitly mapped bookable event types |
| `GET` | `/api/v1/scheduling/session-types/{eventTypeId}/availability` | Athlete | Normalized UTC Calendly slots (maximum 31-day range) |
| `POST` | `/api/v1/scheduling/bookings` | Athlete | Native booking; identity comes from the bearer token |
| `GET` | `/api/v1/sessions` | Both | Ownership-scoped, cursor-paginated schedule |
| `GET` | `/api/v1/sessions/upcoming` | Both | Upcoming scheduled sessions |
| `GET` | `/api/v1/sessions/{id}` | Both | Ownership-scoped session details |
| `POST` | `/api/v1/sessions/{id}/cancel` | Both | Native Calendly cancellation, retained in history |
| `GET` | `/api/v1/sessions/{id}/reschedule` | Both | Calendly reschedule-flow URL |
| `POST` | `/api/v1/webhooks/calendly` | Signed anonymous | Fast, idempotent raw webhook receipt |
| `POST` | `/api/v1/scheduling/refresh` | Admin | Enqueue an on-demand reconciliation run |

Calendly provider DTOs and credentials are not part of the mobile contract. Dates are UTC.
Booking requires an `Idempotency-Key` request header and never alters package balance; attendance remains
Phase 6. New stable scheduling errors include `CALENDLY_UNAVAILABLE`, `EVENT_TYPE_INVALID`,
`SLOT_UNAVAILABLE`, `BOOKING_IN_PROGRESS`, `CALENDLY_RATE_LIMITED`, location/time-zone validation,
and `SESSION_NOT_FOUND`.

---
