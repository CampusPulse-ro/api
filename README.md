# api

Backend API for CampusPulse, shared by the [`mobile`](https://github.com/CampusPulse-ro/mobile)
and [`web`](https://github.com/CampusPulse-ro/web) clients.

- **Stack:** .NET 10 (ASP.NET Core) · PostgreSQL 18 · EF Core 10 (Npgsql)
- **Contract:** [`openapi/v1.json`](openapi/v1.json), committed. The clients generate their typed
  API client from it (see [API contract](#api-contract)); the running API also serves it at
  `/openapi/v1.json` in every environment.

## Layout

```
src/CampusPulse.Domain          entities + pure logic. No dependencies, no EF, no web.
src/CampusPulse.Infrastructure  EF Core, DbContext, (later) migrations.
src/CampusPulse.Api             ASP.NET Core host, DI wiring, endpoints.
tests/CampusPulse.Domain.Tests  unit tests for the pure logic.
tests/CampusPulse.Api.Tests     in-process tests of the HTTP surface (WebApplicationFactory).
```

## Configuration

Environment variables only:

| Variable | What |
|---|---|
| `ConnectionStrings__Postgres` | Npgsql connection string. Required: startup fails fast without it. The database does not have to be reachable for the API to start. |
| `Cors__AllowedOrigins__<n>` | browser origins allowed to call the API; `https://*.example.com` allows any subdomain (Cloudflare PR previews). None set = no browser origin allowed |
| `Logging__File__Path` | also write the logs to this file (see [Logs](#logs)). Unset = stdout only. If set and the file can't be written, startup fails |
| `Logging__File__FileSizeLimitBytes` | roll the file at this size; default 10485760 (10 MB) |
| `Logging__File__RetainedFileCountLimit` | files kept, the live one included; default 10 |
| `Logging__LogLevel__<category>` | the usual .NET log levels, for stdout and the file alike; defaults in `appsettings.json` (Information, `Microsoft.AspNetCore` at Warning, `Microsoft.AspNetCore.DataProtection` at Error: sign-in registers Data Protection, which nothing uses (bearer tokens only), and with no home directory, as for the Pi's service users, it warns at every start that its keys are in memory. Lower it again once a feature protects data across restarts; `Microsoft.EntityFrameworkCore` at Warning, so SQL commands aren't logged: `Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Information` shows them while debugging) |
| `Auth__TenantId` | UPT's Entra tenant id (`6bb41fe4-40a3-4a10-b6cd-38278e78b21a`). With `Auth__ClientId` unset too, sign-in is off and every endpoint that needs it answers 401 (see Sign-in) |
| `Auth__ClientId` | the app registration's client id (one registration for web, mobile and the API) |
| `Auth__SigningKey` | the key our own tokens are signed with (HS256): base64 of at least 32 random bytes (`openssl rand -base64 32`), one per environment, a secret. Unset: no sessions are issued (`/auth/*` answers 503; see [Sign-in](#sign-in)), except in Development, where each start makes one up. Not base64 or too short: the start fails. Changing it signs every access token out (refresh tokens keep working) |
| `Email__ResendApiKey` | the [Resend](https://resend.com) API key sign-in codes are sent with (see [Email sender](#email-sender)), a secret. Unset: email sign-in answers 503, except in Development (codes go to the log) |
| `Email__From` | the sender, default `CampusPulse <no-reply@campuspulse.thorsp.net>`; its domain must be verified at Resend. Keep it on campuspulse.thorsp.net: the email's one link goes there, and a link off the sender's domain is a phishing signal (#73) |
| `Email__ReplyTo` | the Reply-To of every email, default `campuspulse@thorsp.net` (a real address, forwarded by Cloudflare Email Routing); empty: none. Must be one plain address: anything else stops the API at startup, since Resend would refuse every email |
| `HTTPS_PROXY`, `NO_PROXY` | on the Pi, the egress proxy the API reaches Microsoft, Expo, Resend and Campus Virtual through (see Sign-in, Push notifications, Email sender, Campus Virtual) |
| `Push__Expo__AccessToken` | optional: an Expo access token, sent as `Authorization: Bearer` to Expo's push API. Needed only once "enhanced security for push notifications" is turned on for the Expo project |
| `Reminders__Enabled` | `false` stops sending class reminders (see [Class reminders](#class-reminders)); default `true`. The tests turn it off |
| `RateLimits__Enabled` | `false` turns the rate limits off (load tests, an emergency); default `true`. See [Rate limits](#rate-limits) |
| `RateLimits__<bucket>__Burst`, `RateLimits__<bucket>__PerMinute` | the token buckets: `SignedIn` (per student) 100 / 100, `Anonymous` (per client IP) 300 / 300, `Writes` 30 / 30, `Auth` (`/auth/*`, per client IP) 300 / 300, `Account` (`POST`/`DELETE /me`, linking UPT) 10 / 1, `CampusVirtual` (`/me/campus-virtual*`, per student) 60 / 30, `CampusVirtualFiles` (`/me/campus-virtual/files/*` and file links, per student; instead of `CampusVirtual`) 120 / 120. A value below 1 fails the start |
| `RateLimits__EmailStart__Limit`, `RateLimits__EmailStart__WindowMinutes` | `POST /auth/email/start` per client IP: 20 an hour by default, to be 200 (a campus shares one address) once the email plan allows it; the per-address limits stay |
| `TimetableCache__VersionCheckSeconds` | how often, at most, the cached timetable asks the database whether an import ran; default `10` (see [Timetable cache](#timetable-cache)) |
| `Limits__MaxRequestBodyBytes` | the largest request body Kestrel takes; default `16384` (16 KiB). Larger is a 413 ProblemDetails. A Campus Virtual submission has its own (`CampusVirtual__MaxSubmissionBytes`) |
| `Limits__RequestTimeoutSeconds` | a request running longer is cancelled and answered 504 ProblemDetails; default `30` |
| `Database__MaxPoolSize`, `Database__MinPoolSize` | the Npgsql connection pool of one process. Set, they win over the connection string; unset, a size in the connection string is kept, else `20` and `0` |
| `Metrics__Port` | serve [metrics](#metrics) on `127.0.0.1:<port>`. Unset (the default): no metrics. A port the API already listens on fails the start |
| `CampusVirtual__KeyFile` | the key file students' Campus Virtual tokens are encrypted with (see [Campus Virtual](#campus-virtual)), a secret. Unset: `/me/campus-virtual*` answers 503 `campus-virtual-not-configured`, except in Development (a key per process). A file that can't be read or isn't valid fails the start |
| `CampusVirtual__BaseUrl` | the Moodle site, default `https://cv.upt.ro`; the throwaway test Moodle for a local check (never point writes at a real student's site from a test) |
| `CampusVirtual__TokenLifetimeDays` | the site's token lifetime, default `84` (UPT keeps Moodle's 12 weeks): only for `expiresAt` |
| `CampusVirtual__CallTimeoutSeconds`, `CampusVirtual__UploadTimeoutSeconds` | one web service call's timeout, default `20`; a submission with files (the request and each upload), default `300` |
| `CampusVirtual__MaxSubmissionBytes` | the largest submission request, files and fields together; default `110100480` (105 MiB: UPT allows 100 MB a file) |
| `CampusVirtual__MaxCallsPerSecond` | the most calls this process makes to Campus Virtual a second, every student's together (web service calls, uploads, file fetches); default `8` (see [Limits and timeouts](#campus-virtual-limits-and-timeouts)) |
| `CampusVirtual__MaxReadsPerStudent`, `CampusVirtual__MaxActionsPerStudent`, `CampusVirtual__MaxDownloadsPerStudent` | how many of one student's Campus Virtual requests run at once: screens' reads, writes and quiz calls, files; default `4`, `4`, `3` |
| `CampusVirtual__DownloadTimeoutSeconds`, `CampusVirtual__DownloadIdleSeconds` | how long a whole download may take, default `1800`, and how long it may stand still, default `60` |
| `CampusVirtual__FileLinkMinutes` | how long a file link works (see [Campus Virtual](#campus-virtual)), 1 to 60 minutes; default `10` |
| `CampusVirtual__SecureWindowQuizzes` | where a quiz with the teacher's secure window (every UPT quiz) is taken: `InApp` (default; the client enforces the window's rules, `restrictions.secureWindow`) or `CampusVirtual`. Another value stops the API at startup ([quizzes](#campus-virtual), #118) |
| `CampusVirtual__QuizOpenBook` | `true`: "open book", the client applies no secure-window restriction in an in-app attempt (`restrictions: { secureWindow: false, openBook: true }`); default `false` |
| `CampusVirtual__MaxConnections`, `CampusVirtual__MaxDownloadConnections` | the most connections one process opens to Campus Virtual at once, for calls and uploads, and for downloads (more wait); default `16` and `16`. On the Pi each is a tunnel of the egress proxy stage and prod share, sized for both (`MaxClients` in [`deploy/pi/tinyproxy.conf`](deploy/pi/tinyproxy.conf)) |
| `Converter__Endpoint`, `Converter__CacheDirectory` | the office-file converter's socket (`host:port`; on the Pi `127.0.0.1:5096`) and the folder its PDFs and students' own files go in (on the Pi the unit's `CacheDirectory=`, `/var/cache/campuspulse-<env>`). Either unset: previews and conversions answer 503 `conversion-unavailable` (`off`). See [Office previews](#office-previews) |
| `Converter__CacheMaxBytes`, `Converter__MaxSourceBytes`, `Converter__UploadHours`, `Converter__TimeoutSeconds` | the cached previews' cap, default `2147483648` (2 GiB; past it the least recently opened go); the largest file converted, default `52428800` (50 MiB); how long a student's own converted file is kept, default `24` hours; one conversion's time limit, request to PDF, default `120` s |
| `Converter__MaxPendingPerStudent`, `Converter__MaxUploadsPerStudent`, `Converter__UploadsMaxBytes` | the most files one student may have waiting or converting at once, default `5`; of their own files kept, default `10`; the room every student's own files take together (waiting files and PDFs), default `2147483648` (2 GiB) |

## Sign-in

CampusPulse has its own accounts (CampusPulse-ro/api#63). A student signs in with **an email and a one-time code**, or
with **UPT Microsoft** ("Continue with UPT"); UPT can also be linked to an email account later. Either way the API
issues **its own tokens**: a short access token and a refresh token. The app works without UPT (timetable, rooms,
reminders, manual deadlines); linking UPT adds Microsoft-verified student status and, on the phone, Campus Virtual.

**Every endpoint needs a bearer token** except `/`, `/health*`, `/openapi/v1.json` and `/auth/*`: a fallback policy
protects anything not marked `.AllowAnonymous()`, so a new endpoint is protected by default, and the contract marks
every other operation as needing the bearer token. Two kinds of bearer token are accepted, chosen by the token's issuer:

- **Ours** (issuer `campuspulse`), what every client sends from now on: a JWT signed with `Auth__SigningKey` (HS256),
  audience `campuspulse-api`, `sub` = the account id, `amr` = how the student signed in (`email` or `upt-microsoft`),
  `rth` = the hash of the refresh token it came with, valid **15 minutes**. Checked without the database; its first use
  notes there that the client has that refresh token (below).
- **A UPT Entra access token** (today's scheme), so installed app versions keep working: checked as below, and the
  account found through its `upt-microsoft` identity. Clients otherwise send Entra tokens only to `/auth/microsoft` and
  to link UPT.

Anything else is 401, logged at Warning with the reason (never the token).

### Endpoints

All JSON; errors are ProblemDetails whose **`type`** is stable and says which (the title and detail are for people). On
every endpoint, a request that doesn't match the contract (a body that is missing, isn't JSON or lacks a required field,
a query parameter of the wrong type) is **400** `invalid-request`, and a body over the size limit **413**
`body-too-large`. A malformed id in the path (`/me/deadlines/abc`) matches no route: 404.

| Method + path | Auth | Request → answer |
|---|---|---|
| `POST /auth/email/start` | none | `{ "email": "ana@example.com", "language": "en" }` (`"en"` or `"ro"`, the email's language) → **202** `{ "expiresInSeconds": 600, "resendAfterSeconds": 60 }`, **always**, whether or not an account has the address (signing in creates one, so nothing is revealed). Sends "Your CampusPulse sign-in code" (the code is in the body, not the subject). **400** `invalid-email`; **429** `too-many-codes` (with `Retry-After`) or the per-IP limit; **503** `email-unavailable` |
| `POST /auth/email/verify` | none | `{ "email": "ana@example.com", "code": "123456" }` → **200** `TokenResponse`, `isNew: true` when the account was made now. **400** `invalid-code` (wrong, expired or used; the attempt counts), **400** `code-burned` after 5 wrong attempts: ask for a new code. **409** `account-uses-another-email` with `"emailHint": "s***@gmail.com", "uptLinked": true`: an account's email was changed away from this address (see [Changing the email](#changing-the-email)): sign in with that email, or with UPT when `uptLinked` |
| `POST /auth/microsoft` | none | `{ "accessToken": "<Entra token for api://<client>/access_as_user>", "createNew": false }` (`createNew` optional) → **200** `TokenResponse`. **409** `upt-previously-linked` with `"emailHint": "s***@gmail.com"` when the student unlinked this UPT account from that account (see [UPT unlinked](#upt-unlinked-from-an-account)); send again with `"createNew": true` to make a new account instead (`createNew` means nothing without that 409: a UPT account that wasn't unlinked signs in or links as usual). **422** `microsoft-token-invalid`, **503** `microsoft-unavailable` |
| `POST /auth/microsoft/reconnect/start` | none | `{ "accessToken": "<Entra token>", "language": "en" }` (`language` optional) → **202** `{ "expiresInSeconds": 600, "resendAfterSeconds": 60, "emailHint": "s***@gmail.com" }`: a code goes to the account it was unlinked from. **409** `nothing-to-reconnect` (it is linked, or was never unlinked), **422** `microsoft-token-invalid`, **429** `too-many-codes`, **503** `email-unavailable` |
| `POST /auth/microsoft/reconnect/verify` | none | `{ "accessToken": "<Entra token>", "code": "123456" }` → **200** `TokenResponse` as that account, UPT linked again (also when the UPT account is linked already, e.g. a double tap: it signs in as `POST /auth/microsoft` would). **400** `invalid-code` / `code-burned`, **409** `nothing-to-reconnect` (never unlinked) / `already-linked` (that account has linked another UPT account since), **422** `microsoft-token-invalid` |
| `POST /auth/refresh` | none | `{ "refreshToken": "…" }` → **200** `TokenResponse` with **both tokens new**; the old refresh token stops working. **401** `refresh-invalid`: expired, revoked, or already used (then its whole session is revoked): sign out. **401** `session-ended` (#265): the student ended the session, by signing out or from another device (`sign-out-others`, a change of the email): do all that a sign-out does, also with work kept on the device |
| `POST /auth/sign-out` | none | `{ "refreshToken": "…" }` → **204**, also for an unknown or revoked token. Ends that session |
| `POST /me/sessions/sign-out-others` | bearer | → **200** `{ "signedOut": 2 }`: every other session of the account ended ([sessions](#sessions)). **409** `session-unknown` when the access token doesn't say its session (an Entra token): refresh, then ask again |
| `PUT /me/language` | bearer | `{ "language": "en" \| "ro" }`: the app's, for the notifications ([language](#notification-language)). **204**; **404** `account-gone` |
| `GET /me` | bearer | → **200** `Me`; **404** `account-gone` when the account is gone (every per-student endpoint answers this) |
| `POST /me` | bearer | installed apps only (Entra token): creates the account (**201**) or returns it (**200**), by the rules of `POST /auth/microsoft`: **409** `upt-previously-linked` too. With our token: **200**, or **404** once deleted |
| `DELETE /me` | bearer | → **204**, also when there was nothing to delete (see [Data](#data)) |
| `POST /me/identities/upt-microsoft` | bearer | `{ "accessToken": "<Entra token>" }` → **200** `Me`. **409** `identity-in-use` (that UPT account belongs to another CampusPulse account; accounts aren't merged), **409** `already-linked` (this account has another UPT account), **409** `link-code-required` with `"emailHint": "a***@gmail.com"` when it needs a code from the account's email (next rows), **422** `microsoft-token-invalid` (not a 401: the session is fine, the Microsoft token isn't). When another account takes the UPT address at the same moment, UPT is linked without it |
| `POST /me/identities/upt-microsoft/link/start` | bearer | `{ "language": "en" }` (`language` optional), after a `link-code-required`: a code goes to the account's email → **202** `{ "expiresInSeconds": 600, "resendAfterSeconds": 60, "emailHint": "a***@gmail.com" }`. **409** `link-code-not-needed` (link without one, or UPT is linked), **429** `too-many-codes`, **503** `email-unavailable` |
| `POST /me/identities/upt-microsoft/link/verify` | bearer | `{ "accessToken": "<Entra token>", "code": "123456" }` → **200** `Me`, also when it is linked already (a double tap). **400** `invalid-code` / `code-burned`, and the 409s and 422 of the link; a refused link leaves the code usable |
| `DELETE /me/identities/upt-microsoft` | bearer | → **204**, also when none is linked. **409** `last-sign-in-method` when the account has no verified email (add one first, below); **409** `unlink-code-required` with `"emailHint": "s***@student.upt.ro"` for **14 days after the account's email was changed or added** (unlink with a code, next rows); **409** `unlink-too-soon` with `availableAt` when it was added and UPT gives no address to send a code to. The unlink is remembered: see [UPT unlinked](#upt-unlinked-from-an-account). The Campus Virtual connection, made as that UPT account, is forgotten with it ([Campus Virtual](#campus-virtual)) |
| `POST /me/identities/upt-microsoft/unlink/start` | bearer | `{ "language": "en" }` (`language` optional), after an `unlink-code-required`: a code goes to the address the account had before its email changed (before the first of several changes; for an added email, the UPT address) → **202** `{ "expiresInSeconds": 600, "resendAfterSeconds": 60, "emailHint": "s***@student.upt.ro" }`. **409** `unlink-code-not-needed` (`DELETE` does it, or nothing is linked), **409** `unlink-too-soon`, **429** `too-many-codes`, **503** `email-unavailable` |
| `POST /me/identities/upt-microsoft/unlink/verify` | bearer | `{ "code": "123456" }` → **204**, also when UPT is unlinked already (a double tap). **400** `invalid-code` / `code-burned`, and the 409s of `DELETE` |
| `POST /me/email/start` | bearer | `{ "email": "ana@example.com", "language": "en" }` (`language` optional): an account without a verified email adds one → **202** like `/auth/email/start` (and its per-network limit). **400** `invalid-email`, **409** `email-already-verified` (it has one: change it below), **409** `email-in-use` (another account has it), **429** `too-many-codes`, **503** `email-unavailable` |
| `POST /me/email/verify` | bearer | `{ "email": "ana@example.com", "code": "123456" }` → **200** `Me` with the email (also when it was added already: a retry). **400** `invalid-code` / `code-burned`, and the refusals of the start |
| `POST /me/email/change/start` | bearer | `{ "email": "ana.pop@gmail.com", "language": "en" }` (`language` optional): an account with a verified email replaces it (see [Changing the email](#changing-the-email)). A code goes **to the new address**, and, when **no linked UPT account stands for the owner**, one to its **current** address too → **202** `{ "expiresInSeconds": 600, "resendAfterSeconds": 60, "currentCodeRequired": true }` (and the per-network limit of `/auth/email/start`). **400** `invalid-email`, **409** `no-email` (add one above), **409** `email-unchanged` (it is the account's address already; nothing sent), **409** `email-in-use`, **429** `too-many-codes`, **503** `email-unavailable` (for either address) |
| `POST /me/email/change/verify` | bearer | `{ "email": "ana.pop@gmail.com", "code": "123456", "currentCode": "654321", "language": "en" }` (`currentCode` only when the start said `currentCodeRequired`; `language` optional: the notice's) → **200** `Me` with the new email (also when it is the account's address already: a retry). A notice goes to the old address. **400** `current-code-required`; a wrong code: **400** `invalid-code` / `code-burned` (the new address's) or `invalid-current-code` / `current-code-burned`, the type naming the first wrong one and `"wrongCodes": [{ "field": "code", "burned": false, "expired": false }, { "field": "currentCode", "burned": true, "expired": false }]` giving every wrong one: `burned` (5 wrong tries) or `expired` (no code to match any more: expired, used, or none sent) means send new codes (start again), neither means retype it; a right one stays usable; **409** `email-changed` (the account's email changed since the codes were sent: start again); and the refusals of the start except `email-unchanged` |
| `GET /me/deadlines?from=&to=` | bearer | → **200** `[Deadline]` by `dueAt`; `from`/`to` optional instants, both included |
| `POST /me/deadlines` | bearer | `{ "title": "Lab 3 report", "course": "MSA", "dueAt": "2026-11-30T21:59:00Z", "notes": "PDF" }` (`course`, `notes` optional; `title`, `dueAt` required) → **201** `Deadline`. **400** `invalid-deadline` (title 1-200, course ≤ 200, notes ≤ 2000, `dueAt` from 2000 to before 2100), **400** `invalid-request` without `dueAt`, **409** `deadline-limit` (500 per student) |
| `PATCH /me/deadlines/{id}` | bearer | any of `{ "title", "course", "dueAt", "notes", "done" }`; a missing field is unchanged; `title`, `dueAt` and `done` can't be null (**400** `invalid-deadline` / `invalid-request`); a null `course`/`notes` is unchanged and `""` clears it → **200** `Deadline`; **404** for an id that isn't the student's |
| `DELETE /me/deadlines/{id}` | bearer | → **204** |

```jsonc
// TokenResponse
{ "accessToken": "eyJ…", "accessTokenExpiresAt": "2026-11-23T12:15:00+00:00",
  "refreshToken": "q3V…43 chars", "refreshTokenExpiresAt": "2027-01-22T12:00:00+00:00",
  "isNew": true, "user": /* Me */ }
// Me (GET /me, and user above)
{ "id": "01a1…", "email": "ana@example.com", "displayName": "Ana Pop",
  "identities": [{ "provider": "upt-microsoft", "email": "ana.pop@student.upt.ro", "linkedAt": "2026-11-23T12:00:00+00:00" }],
  "uptLinked": true,
  "emailIsUpt": false } // the email is a UPT address (upt.ro or a subdomain): offer to change it
// Deadline
{ "id": "01a1…", "title": "Lab 3 report", "course": "MSA", "dueAt": "2026-11-30T21:59:00+00:00", "notes": "PDF",
  "done": false, "createdAt": "…", "updatedAt": "…" }
```

### Accounts, codes and sessions

- **An account's email is verified**: confirmed with a code, or a UPT account's address when it is one of UPT's own
  (`upt.ro` or a subdomain such as `student.upt.ro`). Microsoft doesn't vouch for a token's `email` claim, and a tenant
  can put any address there, so a UPT token's other addresses are only shown on the identity: they link nothing and
  open nothing. It is unique and stored normalized (trimmed, lowercase). An email account's first name is the
  address's local part; linking UPT sets the UPT name. It changes only when the student changes it
  (`/me/email/change/*`), never by a sign-in.
- **Codes:** 6 digits, valid **10 minutes**, **5 wrong attempts** then burned; a new code replaces the last; only a
  salted SHA-256 is stored. An address gets **3 codes per 15 minutes and 10 a day**, both counted per network;
  `/auth/email/start` is also limited per client IP (20 an hour), and every `/auth/*` call (300 a minute per IP): see [Rate limits](#rate-limits).
- **Email sign-in finds** the account with that verified email; else one without an email whose linked UPT account has
  it (a UPT address; it becomes the account's email); else, when an account's email was **changed away** from it,
  **409 `account-uses-another-email`** with that account's email masked (`emailHint`) and whether it has UPT linked
  (`uptLinked`): no session and no new account;
  else an account with another email whose linked UPT account has it; else makes a new one.
- **UPT sign-in finds** the account of that UPT account; else, when the student unlinked it from an account, **links
  nothing by itself** (below); else **links automatically** to an account whose verified email is the UPT account's, or
  was until the student changed it (both addresses are verified, so it is the same person), and that has no UPT
  account yet; else makes a new one, with
  the UPT address unless another account has it or it isn't a UPT one (then the account has no email, and can only sign
  in with UPT until it adds one with `/me/email/*`). Every UPT sign-in ends in a CampusPulse account: there are no
  UPT-only sessions.
- **Codes** are the same for every flow that proves an address (email sign-in, reconnecting UPT, adding an email,
  changing it): one live code per address, the same limits, and spaces typed inside a code are ignored.
- **Refresh tokens:** 256 random bits (base64url), stored as their SHA-256, **60 days** from each refresh, replaced on
  every refresh. One sign-in on one device is one *family*; a token that was already replaced, shown again, means it was
  copied, and revokes the family. Except when the client may never have got the replacement: its answer was lost (a
  dropped connection, the app closed before it came), whenever that was, or, for **one minute**, it sent two refreshes at
  once. The retry then gets **the same refresh token** that answer held (a token's replacement is an HMAC of it under a key
  derived from `Auth__SigningKey`) with a new access token. So a family never has two live tokens, and every answer a client
  may keep holds the live one. The replacement counts as received once its access token is used (`received_at`), so **store
  the refresh token before using the access token**; after that, or once it was refreshed itself, the old one signs the
  device out. Clients still refresh one request at a time.
- <a id="sessions"></a>**Ending a session** (one family; signed out, its token reused, `sign-out-others`, or **another device changed the
  account's email**) revokes its refresh token, refuses its access tokens at once (`EndedSessions`, in memory for as long
  as they could live) and forgets the **push device** it registered (`push_devices.session_id`, #167). The devices of a
  session that expired unused go with the hourly job.
- Logged as counts only (`Email code sent (SignIn)`, with `ReconnectUpt`, `AddEmail`, `ChangeEmail` or `ConfirmEmailChange` for the other flows, `Signed in with UPT (new account: True)`, `A refresh token was used
  again: its session was revoked`): never a code, a token or an address. An hourly job deletes expired refresh tokens
  and an address's code row a day after its last code.
- **Unconfigured:** without `Auth__SigningKey` (outside Development, where a key per process is made up) no session is
  issued: `/auth/*` answers 503 `sign-in-unavailable` and only UPT Entra tokens work. Without `Auth__TenantId` /
  `Auth__ClientId`, UPT tokens are refused and `/auth/microsoft` answers 503 `microsoft-unavailable`. Either way nothing
  gets in anonymously; the start logs a warning.

### Changing the email

Codes to UPT's Outlook mailboxes land in Junk (Microsoft doesn't trust the sending domain yet, #73), while Gmail delivers
them. So a student may **replace the account's email with a personal one** (#75, Sebastian's decision): every code goes
there from then on.

1. **When to offer it:** when `user.emailIsUpt` is true, in `GET /me` and in every sign-in's `TokenResponse.user`. Right
   after "Continue with UPT" made the account (`isNew && user.emailIsUpt`) is a good moment, and in the account
   settings any time.
2. `POST /me/email/change/start { email, language }` sends a code **to the new address**;
   `POST /me/email/change/verify { email, code, language }` makes it the account's email and answers `Me`.
   - **Without a UPT link that stands for the owner, the current address confirms too** (`currentCodeRequired: true` in the
     202; always go by it). A link does when the account was made with it, when its address is the account's email, or when
     it is at least 14 days old. Else the current address gets a code
     ("Someone signed in to your account … asked to change its email to n***@gmail.com"), and verify needs it as
     `currentCode`. Without UPT there is no way back into an account whose email someone else moved: email sign-in to
     the old address answers `account-uses-another-email`. With UPT linked the owner gets back in through UPT, so the
     new address's code is enough. That is the case this feature exists for: a UPT current address, whose codes land in
     Junk. An account made by email with its UPT address and no UPT link gets that code in Junk too; linking UPT first
     avoids it.
   - The two codes are issued together and **sent in parallel, all or nothing** (#81). A 429 at either address issues
     neither (`Retry-After`: the longer wait). When either email can't be sent, the answer is 503 `email-unavailable`
     and both codes are withdrawn once the sends are done. A delivered code works until then. The failed email doesn't
     count against its address's limit, but the delivered one does, so a failing address can't be used to mail
     another without end.
   - The codes are used only when all of them are right. A wrong one counts its own attempt (5 burn it) and leaves the
     right one usable, so a typo in one field costs nothing in the other.
   - **For 14 days after a change, unlinking UPT needs a code from the address the account had before** (the one before the
     first of several changes; back to that address, nothing is needed): `DELETE /me/identities/upt-microsoft` answers 409
     `unlink-code-required`, and `…/unlink/start` and `…/unlink/verify` do it. The same after an email was *added* to an
     account that had none, with a code to the UPT address (#151).
3. Then email sign-in, reconnecting UPT and every other code use the new address. UPT stays linked: "Continue with
   UPT" still signs in, and never brings the UPT address back. A display name that was the old address's local part
   (an email account's first name) becomes the new address's; a real name (Microsoft's) stays (#81).
4. **The old address is remembered** (`previous_emails`) so it never leads to a second, empty account. An email code to
   it answers `account-uses-another-email` (above): no session and no new account. "Continue with UPT" with it (a UPT
   address) reaches the account through its linked UPT account. If UPT was never linked, it links to the account as it
   would have before the change. So the old UPT address opens the account **only through UPT**. Changing back to an old
   address makes it current again.
5. The **old address gets a notice** ("Your CampusPulse email was changed to n***@gmail.com", in `language`), with no
   code and the same one link and Reply-To as the code emails. A change needs only a session and the new address, so the
   notice is how the owner learns of a change they didn't make (someone holding their session); they can reply to it.
   It is best effort: when it can't be sent, the change stands (`The email-changed notice to the old address wasn't
   sent`).

Race-safe like adding one: the codes' use and the change commit in one transaction with the code rows (locked in
address order) and the account's row locked, so a double tap's second request finds the change made (200), and two
changes at once run one after the other (the second replaces the first's address and notifies it). Other sessions stay
signed in.

### UPT unlinked from an account

Sebastian's rule (2026-11-30, #65): *"if a user chose to cut it off then I see no point in trying to link it again until
they decide … our app only works with our account alone or both, no UPT-alone account"*. When a student unlinks UPT
(`DELETE /me/identities/upt-microsoft`), the API remembers it (`unlinked_identities`), and that UPT account is **never
linked to an account by itself again**:

1. **"Continue with UPT"** (`POST /auth/microsoft`, and an installed app's `POST /me`) answers **409
   `upt-previously-linked`**, with `emailHint`: the account's email, masked (`s***@gmail.com`). No account is chosen.
2. The app offers two choices:
   - **Reconnect to that account:** `POST /auth/microsoft/reconnect/start { accessToken }` emails a code to the
     account's verified email (the same code and limits as email sign-in); `POST /auth/microsoft/reconnect/verify
     { accessToken, code }` links UPT back and signs in as that account.
   - **Make a new account:** `POST /auth/microsoft { accessToken, createNew: true }`: a fresh account with UPT linked;
     its email is the UPT address only if no other account has it.
3. Linking it again from the account (`POST /me/identities/upt-microsoft`, signed in) forgets the unlink too.

Deleting the account deletes the record, so the UPT account is free again (a new sign-in makes a new account, or links
by its address). Installed app versions can't reconnect: their `POST /me` gets the 409, and the student needs the
current app. Unlinks made before this release (v0.4.x) weren't recorded, so those UPT accounts still link by address
once.

### UPT Microsoft (Entra) tokens

A UPT token, as a bearer or in `/auth/microsoft` and linking (checked the same way in both), is accepted only if it:

- is signed with RS256 by Microsoft (keys from the tenant's metadata);
- has the issuer `https://login.microsoftonline.com/<tenant>/v2.0` exactly (v2 tokens; see below);
- has an audience of the client id or `api://<client-id>`, and was issued to this app (`azp` = the
  client id);
- has `tid` equal to the tenant, and no `idp` other than the tenant's own: **guests are refused**;
- has `access_as_user` in `scp`, so app-only tokens and ID tokens are refused;
- has an `oid` and hasn't expired.

Its email is `email`, else the UPN in `preferred_username`. **Who gets in with UPT:** every member of the tenant,
students and staff alike. **At startup** the API loads the tenant's metadata in the background: one Information line if
it can, an Error if it can't reach Microsoft; until it loads, requests with a UPT bearer answer 500 (a server fault, so
clients don't send the student back to sign in) and `/auth/microsoft` answers 503.

### What clients must do

- **Sign-in screen:** "Continue with UPT" (the Microsoft flow, then `POST /auth/microsoft` with its access token), or
  email → `POST /auth/email/start` → the 6-digit code → `POST /auth/email/verify`. Offer "resend" after
  `resendAfterSeconds`; show `invalid-code` and `code-burned`.
- **Keep our refresh token** (mobile: SecureStore; web: localStorage), send our access token as the bearer, refresh
  before `accessTokenExpiresAt` and retry once on a 401. **One refresh at a time** (a retry of a lost refresh within a
  minute is fine). When refresh answers 401, sign out
  locally. On sign-out call `POST /auth/sign-out` with the refresh token, then drop both.
- **Offer "sign out other devices"** in the account settings (`POST /me/sessions/sign-out-others`), after a confirmation;
  changing the email does it by itself, so say so there. After either, the app registers for push again
  (`POST /me/devices`).
- **Link UPT:** run the Microsoft flow, then `POST /me/identities/upt-microsoft` with its access token. On `link-code-required` (#263): `link/start`, ask for the
  code sent to `emailHint`, then `link/verify` with the same access token. It is a second way into the account, so an account with an email of its own
  confirms it there; not within 15 minutes of an email sign-in in the same session, nor for the UPT account of that very address. The account's address gets a
  notice of every link. Unlink with
  `DELETE`, after a confirmation; the server refuses unlinking the last sign-in method (`last-sign-in-method`): offer
  "add an email" (`/me/email/start` → code → `/me/email/verify`) first.
- **Offer a personal email** when `user.emailIsUpt` (see [Changing the email](#changing-the-email)):
  `/me/email/change/start` → code from the new address (and, when `currentCodeRequired`, a second field for the code
  sent to the current address) → `/me/email/change/verify`. On a 400, mark each field in `wrongCodes`: "send new
  codes" (start again) when it is `burned` or `expired`, else "check the code". Say that the old address won't get codes any more.
  On `account-uses-another-email` at email sign-in, say the account signs in with `emailHint` now, and add "or Continue
  with UPT" only when `uptLinked`.
- **`upt-previously-linked`** from "Continue with UPT": show the two choices below with `emailHint`.
- Treat a **404 `account-gone`** as "this account no longer exists" (deleted, maybe from another device): sign out
  locally, drop cached data and show sign-in. A **401** means the session (our token) is the problem: refresh. After a **204 from `DELETE /me`**, sign out locally right away.
- **Installed versions** that still send Entra tokens keep working: `POST /me` once right after an interactive sign-in
  (never on app start, or a second device would re-create an account deleted on the first), then the Entra token as the
  bearer.
- Send a random `X-Request-Id` per request, or none, never one fixed per install: a stable id
  would tie all of a student's log lines together, a deleted student's included.
- **Microsoft's authority** is `https://login.microsoftonline.com/<tenant>` (not `/common`, which a single-tenant app
  refuses with AADSTS50194), with the scopes `openid profile offline_access api://<client-id>/access_as_user`. Without
  `profile` the token may lack the name and email.

### Registering the UPT app

Once, by Sebastian, signed in with his `@student.upt.ro` account: a test
on 2026-10-14 showed UPT lets students register apps and consent to their own organisation's apps.

1. entra.microsoft.com → App registrations → New registration: name `CampusPulse`, **single tenant**
   (UPT accounts only).
2. **Authentication:**
   - Single-page application redirect URIs: `http://localhost:5173`,
     `https://staging.campuspulse-web.pages.dev` and `https://campuspulse.thorsp.net`.
   - Mobile and desktop applications: `campuspulse://auth`. Any app on a phone can claim a custom
     scheme; PKCE (expo-auth-session's default) is what keeps a code caught there useless.
   - **Allow public client flows: No.** The SPA and mobile flows don't need it; it only enables
     device-code and password flows.
   - PR previews (`pr-<n>.campuspulse-web.pages.dev`) can't be registered one by one, so they can't
     sign in.
3. **Expose an API:** set the Application ID URI to the default `api://<client-id>`, and add the
   scope `access_as_user` (who can consent: admins and users).
4. **Manifest:** set `"requestedAccessTokenVersion": 2` (in `api`). Without it Entra issues v1
   tokens, whose issuer is `https://sts.windows.net/<tenant>/`, and the API refuses them.
5. **On the Pi:** add `Auth__TenantId=6bb41fe4-40a3-4a10-b6cd-38278e78b21a` and
   `Auth__ClientId=<client-id>` to both env files
   (`/srv/campuspulse/.config/campuspulse/api-{stage,prod}.env`), then restart the services. The
   client id isn't a secret; record it in the Pi's credential registry when it's created. The Pi's
   network guard lets the API out only through the egress proxy, so the env files also need
   `HTTPS_PROXY=http://127.0.0.1:8899` and `NO_PROXY=127.0.0.1,localhost` (see
   [deploy/pi/README.md](deploy/pi/README.md)), and the proxy's allow list must hold
   `login.microsoftonline.com`. Without them the startup check logs an Error and every signed-in
   request fails.

## Running it

```bash
docker compose up -d                       # Postgres on 127.0.0.1:5434
dotnet run --project src/CampusPulse.Api   # http://localhost:5280 (connection string from launchSettings.json)
```

- `GET /health` → `{"status":"ok"}` (liveness; does not touch the database)
- `GET /health/ready` → `{"status":"ok"}`, or **503** `{"status":"unavailable"}` when the database
  can't be reached within 3 s (readiness; the deploy checks this one)
- `GET /openapi/v1.json` → the API contract

## API contract

`openapi/v1.json` is written by the build (`Microsoft.Extensions.ApiDescription.Server`) and
committed. **Regenerating it is just `dotnet build`**: commit the changed file with the change that
caused it. If the file didn't change after an API change, run `dotnet build --no-incremental`. CI
deletes the committed copy, rebuilds it and fails when the result differs ("run dotnet build and
commit openapi/v1.json"); that run also uploads the regenerated file as the `openapi-v1` artifact,
so the fix can be "download and commit". Never edit it by hand. Only per-architecture builds (for
example the linux-arm64 migrations bundle) skip writing it.

The SDK is pinned by `global.json` (10.0.4xx band, latest patch), so every machine and CI generate
the same JSON.

The clients read it straight from GitHub, so they need no token:

```bash
bunx openapi-typescript https://raw.githubusercontent.com/CampusPulse-ro/api/main/openapi/v1.json \
  -o src/api/schema.d.ts
```

and call the API through [`openapi-fetch`](https://openapi-ts.dev/openapi-fetch/) with those types.
`main` in that URL can be a release tag (`…/api/v0.2.0/openapi/v1.json`) to pin a client to a
released contract. List every endpoint change in the PR's "API contract" section, since the
clients follow `main`.

**Writing endpoints so the generated types are right:**

- Write response DTOs as positional records (`record HealthResponse(string Status)`) or with
  `required` members; otherwise their fields come out optional (`?`) in TypeScript.
- Integers are serialized as numbers only (`JsonNumberHandling.Strict`) and enums by their
  camelCase name (`JsonStringEnumConverter` with `JsonNamingPolicy.CamelCase`: `PushPlatform.Ios` is
  `"ios"`), so they become `number` and string unions, not `number | string`.
- Request bodies are read as strictly as the contract describes them: every constructor parameter of
  a body record must be present (`RespectRequiredConstructorParameters`) and an enum is accepted only
  by name, never as a number. A body that can't be read is a **400** ProblemDetails (an empty 400 gets
  one from `UseStatusCodePages`), in every environment.
- Declare every response (`.Produces<T>()`, `.Produces<T>(503)`) so clients get a type for it. Two are added for
  you: a **429** ProblemDetails on every operation but `GET /health` (the rate limits; endpoints mapped through the
  `api` group in `Program.cs` get it), and a
  **304** on the GETs that opt into conditional requests (`.WithHttpCaching(...)`, see [HTTP caching](#http-caching)).

**Error bodies are in the contract too** (#79, `Http/OpenApiProblems.cs`), so the clients get them typed:

- **`ProblemType`**: an enum of every `type` the API sends, each described: our stable slugs (`invalid-code`,
  `upt-previously-linked`, …), and the RFC 9110 links ASP.NET writes for a problem without a type of its own (a 404
  "No such deadline", a 500). Switch on `type`; the title and detail are for people. The list is `ProblemTypes.cs`.
- **`ProblemDetails`**: what every error body has: `type`, `title`, `status`; `detail` when there is more to say; and
  `requestId` (put it in error reports: every log line of the request has it) and `traceId` whenever the request accepts
  JSON (any app does).
- **Extension fields** have their own schemas, built on `ProblemDetails` and referenced by exactly the responses that send
  them:
  - `EmailHintProblem` (`emailHint`): the 409 of `POST /auth/microsoft` and `POST /me`;
  - `AccountUsesAnotherEmailProblem` (`emailHint`, `uptLinked`): the 409 of `POST /auth/email/verify`;
  - `WrongCodesProblem` (`wrongCodes`, items `WrongCode`): the 400 of `POST /me/email/change/verify`.
- Every 429 documents its **`Retry-After`** header (seconds). Every operation with a body lists the **400**
  `invalid-request` and **413** `body-too-large`, one with query parameters the 400, and every one the **500** (an
  unexpected error) and **504** (the request timeout).

When you write a problem:
- Give it a type with `Problems.Of(status, "slug", …)` and add the slug to `ProblemTypes.cs`. `ProblemTypesTests` reads
  the source and fails when a type is sent but not listed, or listed but not sent.
- Declare its status with `.ProducesProblem(status)`. If it carries extension fields, use
  `.ProducesProblemWith(status, OpenApiProblems.<Schema>)` and add the schema in `OpenApiProblems`.

## Data

- `users`: one row per account (CampusPulse-ro/api#63): `id`, `verified_email` (normalized, unique; null for an
  account made with UPT whose address another account had or isn't a UPT one), name, first and last seen.
  - Two columns are the previous release's, kept so it still works on this schema after a rollback (a rollback
    restores code, not schema): `entra_object_id`, the UPT account's `oid` while one is linked (now nullable, still
    unique), and `email` (non-null, not unique; this release keeps it equal to `verified_email`, `''` for none, and never
    reads it). Accounts made by email have no `entra_object_id`, so the previous release doesn't see them. Both columns go
    in a later release (contract).
- `user_identities`: the sign-in methods linked to an account other than its email: one `upt-microsoft` row (`subject`
  = the `oid`, unique per provider; the UPT account's email; when it was linked). The migration made one for every
  existing account.
- `unlinked_identities`: a UPT account the student unlinked from an account (provider, subject, the account, when),
  so it isn't linked again by itself ([UPT unlinked](#upt-unlinked-from-an-account)). In the cascade tree under
  `users`.
- `previous_emails`: an address an account's email was changed away from (the account, the address, when), so a code
  to it never makes a second account ([Changing the email](#changing-the-email)). Kept while the account exists; in the
  cascade tree under `users`.
- `email_sign_in_codes`: per address (normalized; not a key to `users`, since an address that has no account can ask
  for a code): the live code's salted SHA-256, its expiry and failed attempts, and when the last codes were sent (the
  per-address limit). Deleted by the hourly cleanup a day after the last code, and by `DELETE /me` for the account's
  addresses (its email, its UPT account's, and the ones it changed away from).
- `refresh_tokens`: SHA-256 of each refresh token, its family (one sign-in on one device), the sign-in method,
  expiry, when it was revoked and what replaced it. Expired rows are deleted hourly.
- `deadlines`: a student's manual deadlines (title, course, due, notes, done). At most 500 per student.
- `campus_virtual_courses`: per student and Campus Virtual course, its names, when it was listed and when access ended,
  the last visit, the student's section re-tags, and snapshots of the structure and grades (JSON): what "new since your
  last visit", search and history read. `campus_virtual_files`: the files the student's own listings named (the file
  proxy serves only those), with Campus Virtual's URL (no token), name, type, size. Both in the cascade tree under
  `users`; history is deleted by the student or with the account.
- `campus_virtual_discussion_reads`: when a student last opened each forum discussion in CampusPulse (ids and a time):
  what is "new" where Moodle doesn't track read posts for them. In the cascade tree under `users`.
- `notifications`, `notification_settings`, `campus_virtual_poll_states`: a student's inbox (who and where, never a
  message's text; 90 days), which kinds are pushed, and the poller's state. In the cascade tree under `users`.
- `staff_directory`: **no student's data.** The names, work addresses (`@…upt.ro` only) and page links the AC
  departments publish on their staff pages, read weekly (see [Campus Virtual](#campus-virtual) → teachers' addresses).
- `campus_virtual_watches`: the openings a student asked to be reminded of (activity, names, window, when told), under
  their Campus Virtual connection (see [watches](#watches)).
- `campus_virtual_quiz_passwords`: a quiz's password while the student's attempt needs it, encrypted, under their
  Campus Virtual connection (see [Campus Virtual](#campus-virtual) → the quiz password).
- `campus_virtual_assignment_extensions`: an assignment's extension as the student's own read of it last said (the date,
  with the assignment's due and cut-off dates then), for the lists' `extensionDue` (#122), under their Campus Virtual
  connection.
- `campus_virtual_questionnaire_responses`: whether a student's latest response to a questionnaire was begun, being sent or sent, and
  when (never an answer), since Campus Virtual doesn't say once it has closed. Under their Campus Virtual connection; a year after its
  last change it goes.
- `document_conversions`: the converter's queue: a student's preview requests and own files to PDF (name, type, size,
  state; never content), under `users`. `document_previews` and `campus_virtual_file_contents`: the
  converted PDFs' index by content hash and which content each Campus Virtual file URL had (see
  [Office previews](#office-previews)); **no student's data**, except that the preview of a student's own file names their
  account, for the day it is kept, and goes with it. The PDFs themselves are files in the converter's cache, in no backup.
- `campus_virtual_connections`: a student's Campus Virtual token, encrypted (ciphertext, nonce, key version), the Moodle
  account it belongs to (id, username, name), when it was connected, the latest it expires and when it was last used; or,
  once Campus Virtual refused it, none of the token and when it was refused. In the cascade tree under `users`; also
  deleted when UPT is unlinked or the student disconnects (see [Campus Virtual](#campus-virtual)).
- **Everything about a student refers to their `users` row with ON DELETE CASCADE.** `DELETE /me`
  deletes that row, and the database deletes the rest with it: identities, refresh tokens (so every session ends),
  deadlines, settings, device push tokens, any later table. The account's sign-in code rows (keyed by address, not by
  account) are deleted in the same transaction. In EF that's `.OnDelete(DeleteBehavior.Cascade)`, the
  default for a required relationship; `ClientCascade` is not enough, because the delete doesn't
  go through EF's change tracker. The rule covers the whole tree under `users`: a table that
  refers to a per-user table (device tokens under devices) cascades from it too.
  `PerUserDataTests` fails the test run if any key on a path from `users` doesn't cascade, both in
  the EF model and in the migrated database (`pg_constraint`), so a key written by hand in a
  migration is checked too.
- **Per-user data must refer to `users` by foreign key.** A column that only stores the oid or the
  email, with no foreign key, isn't covered: nothing deletes it. Data that can't have a key (a file,
  another service) needs its own step in `AccountDeletion`, added in the same PR as the data.
- `push_devices`: a student's phones, by Expo push token (unique), with platform, notification channels and first and last
  registration (see [Push notifications](#push-notifications)). `push_receipts_pending`: tickets of
  sent notifications whose receipt hasn't been read yet, under their device. Both are in the cascade
  tree: `users` → `push_devices` → `push_receipts_pending`.
- The timetable (see [Timetable](#timetable)): `semesters` (with `teaching_weeks` and
  `non_teaching_days`), `programmes`, `study_groups`, `rooms`, `subjects`, `timetable_slots` (with
  `timetable_slot_groups`), `offered_slots`, `timetable_notes` and `timetable_import_runs`. Written by
  the import only. A student's own rows are `student_settings` (their study group), `student_semesters` (per semester: a group
  picked ahead, and when they answered its subjects step) and `student_subjects` (optional subjects and picked offers), all in the
  cascade tree under `users`.
  - The import never deletes a study group or a subject. One a newer workbook no longer has is
    *retired* (`retired_at`), so the student's row keeps pointing at it, shown as "no longer offered".
  - It does delete offered slots that changed or went: `student_subjects.offered_slot_id` is `SET NULL`,
    so that clears the pick, not the choice.
  - `student_settings.study_group_id` is `SET NULL` and `student_subjects.subject_id` is `CASCADE`. Those
    only matter if a group or subject row is ever deleted by hand.
- Class reminders (see [Class reminders](#class-reminders)): `reminder_settings` (a student's lead; no row = off)
  and `class_reminders_sent` (the reminders that went out, kept 2 days), both in the cascade tree under `users`.
- `account_deletion_counts`: the number of accounts deleted per UTC day, added to in the same
  transaction as the delete. It holds no identifier. The deletion's log line (`Account deleted`)
  names no one either, but like every line of the request it carries the request's scope: request
  id, trace and span ids, connection id and path.
- **Backups:** the production backups dump this database nightly and keep 7 daily, 5 weekly and 12
  monthly copies, plus a weekly copy on a second machine. A deleted account's row therefore
  survives in backups for up to about a year after the delete.
  - Decided (2026-10-14): retention stays as it is. Where users are told (the deletion page, Play's data
    safety form): deleted data stays only in the system-wide backups, is never used for anything, and is
    gone after at most about a year.

## Push notifications

Sent through [Expo's push service](https://docs.expo.dev/push-notifications/sending-notifications/)
(`IPushSender`, implemented by `ExpoPushSender`; FCM/APNs directly would be another implementation).
Every endpoint needs sign-in, and the first and last need an account (404 like `GET /me` otherwise).

- `POST /me/devices` `{ token, platform, channels, language }` (`platform` is `"android"` or `"ios"`): registers the
  app's Expo push token for the student. `channels` (optional) lists the Android notification channels the
  app created; see [Channels](#push-channels). `language` (optional, `"en"` or `"ro"`): the app's; pushes to this phone come in it,
  and it becomes the student's ([language](#notification-language)). **201** when it's new, **200** when it was known (its
  last-registered time is refreshed). **400** ProblemDetails unless `token` looks like
  `ExponentPushToken[…]` or `ExpoPushToken[…]` (letters, digits, `_`, `-`), and **400** too when
  `platform` is missing or isn't one of the two names (a number isn't accepted). A token registered by
  another student moves to this one (another student signed in on the same phone). A student
  keeps at most **10** devices: registering an 11th drops the least recently registered. The device belongs to the
  session that registered it last and goes when that ends ([sessions](#sessions)).
- `DELETE /me/devices` `{ token }`: forgets that device. **204** for any token, also one that isn't
  the student's (nothing happens), so the answer doesn't tell whose a token is; **400** only when the
  body isn't `{ token }`. The token goes in the
  body, not the path, because paths are logged here and by the reverse proxy, and push tokens never
  are.
- `POST /me/notifications/test`: sends a test notification, in each app's language, to the student's devices and
  answers `{ sent }`, the number the push service accepted it for. Once a minute per student (on top of the
  general [rate limits](#rate-limits)):
  **429** with `Retry-After` otherwise. Only a send that reached the push service counts, so after
  `sent: 0` with no devices, or a 502, the next tap sends right away. The limit is kept **in
  memory**: a restart forgets it, each API instance would count on its own, and an entry is dropped
  as soon as its minute is over. **502** when the push service can't be used at all.

**What the clients do:**
- Register (`POST /me/devices`) on **every app launch** (Expo's advice: it keeps the token fresh),
  after `POST /me`, and whenever the Expo push token changes (`addPushTokenListener`).
- Delete it (`DELETE /me/devices`) on sign-out, before dropping the access token.
- `DELETE /me` removes every device with the account.

<a id="notification-language"></a>**Language** (#205). What our notifications say is in one file, `NotificationTexts`, in English and Romanian; what
Campus Virtual, a teacher or another student wrote stays as they wrote it.
- **The apps say theirs**: the phone app with `POST /me/devices` (`language`, on every launch and again when it changes), any app with
  `PUT /me/language` `{ "language": "ro" }` (**204**; **400** for a language the apps don't have). `GET /me` has `language`, the last one
  said (null: none), so an app only sends it when it is another.
- **The inbox** is written in the last language an app said, **a push** in its phone's own, else in the student's; English when nobody
  said one. Each line is written in the language of that moment: what is already in the inbox stays as it is.
- Romanian dates, numbers and plurals are written out there ("joi, 24 dec., 23:43", "9,25 / 10", "20 de locuri"), as the apps show them.

<a id="push-channels"></a>**Channels.** Each kind of push has its own Android channel, so a student can silence one in
Android's settings without the others:

| `channelId` | Kinds |
|---|---|
| `default` | class reminders, the test notification |
| `messages` | `message` |
| `grades` | `grade` |
| `courses` | `announcement` |
| `campus-virtual` | `campusVirtual` |
| `activity-reminders` | `quizOpens`, `signupOpens` |

Android shows nothing for a push to a channel the phone doesn't have. So a push names its channel only when that
device listed it in its last registration. For an older app it names none, and Android shows it on a
"Miscellaneous" channel of its own (Firebase's fallback), not on `default`. Ids the API
doesn't know are ignored. A message's push also carries `tag` and `threadId` = `conversation:<id>`. `tag` (Android)
makes the latest one replace the one shown for that conversation. An opening's (`quizOpens`, `signupOpens`) and a class
reminder's carry a key of their own as `tag` on Android and `collapseId` on iOS, so "is open" replaces "opens in 10 min"
and a push sent twice shows once; an opening's `tag` is its `target`. `threadId` stacks the notifications that share it:
on iOS, where nothing is replaced, a conversation's messages; on Android (from `expo-notifications` 58.1.1) it changes
nothing, since `tag` leaves at most one per conversation.

**Sending, tickets and receipts:**
- Messages go to Expo in batches of 100, through a typed HttpClient with a 15 s timeout.
- Expo answers each message with a ticket. A `DeviceNotRegistered` ticket (the app was uninstalled)
  deletes that device at once. An accepted one is kept in `push_receipts_pending`.
- A background service (`PushReceiptChecker`) runs every 15 minutes. It reads the receipts of the
  tickets that are at least 15 minutes old, in batches of 300, each applied on its own in one
  transaction: first the devices whose receipt is `DeviceNotRegistered`, then the answered rows. A
  batch Expo can't answer keeps its rows for the next pass. Rows older than 24 hours are dropped
  unread. With nothing pending, a pass is one query.
- **A device that registered again after a message was sent is never deleted for that message.** A
  reinstall can bring the same Expo token back, so a late `DeviceNotRegistered` (ticket or receipt)
  deletes the device only if its last registration is older than the send.

- **A push that doesn't get through is tried again** (`PushRetries`, #179): after 30 s, then twice as long each time up to
  5 minutes, while it is worth sending and its inbox item is unread, at most 2 hours. After a timeout Expo may have taken it, so it is sent again at most
  3 times, and only when the second copy replaces the first. Kept in memory: a restart forgets them, the inbox doesn't.

**Logs** carry counts and Expo's error codes (`DeviceNotRegistered`, `MessageTooBig`, a failed
request's `PUSH_TOO_MANY_EXPERIENCE_IDS`…) only, never a push token, user id or email. Expo's own
error texts and details quote tokens, so they're never kept, and a code that isn't ASCII letters and
`_` is logged as `Unknown`.

**Network:** the push client sets no proxy of its own. It uses
[`HttpClient.DefaultProxy`](https://learn.microsoft.com/dotnet/api/system.net.http.httpclient.defaultproxy),
which on Linux comes from `HTTPS_PROXY` / `NO_PROXY`; a test checks the handler keeps that
default. So on the Pi it goes through the egress proxy, whose allow list has `exp.host`
(`deploy/pi/egress-allow`; installing it on the Pi is a manual step, see
[deploy/pi/README.md](deploy/pi/README.md#egress-proxy)).

**Android needs an FCM key at Expo (not part of this API):** Expo delivers to Android through
Firebase Cloud Messaging, so an FCM V1 service account key has to be uploaded to EAS for the app's
Android credentials (`eas credentials`). Sebastian does that. Until then Expo can't deliver to
Android: expect an `InvalidCredentials` error on the ticket or on its receipt, in the logs.

### Class reminders

A push notification before each of a student's classes (CampusPulse-ro/api#53), at the lead they pick. Both
endpoints need sign-in and an account (404 like `GET /me` otherwise).

- `GET /me/reminders` → `{ minutesBefore }`: the lead in minutes, or `null` when reminders are off (the default).
- `PUT /me/reminders` `{ minutesBefore }`: `5`, `10`, `15`, `30` or `60`, or `null` to turn them off; answers the
  same body. **400** ProblemDetails for any other value, a missing field or a non-number.

**What is sent:** one notification per class, to each of the student's devices.
- Title `MSA in 15 min`: the subject's short name (else its name) and the minutes left, which is the lead unless
  the reminder went out late.
- Body `Lab · 303CP`: the kinds and the room, whichever there are (the subject's name when neither).
- Data `{ type: "classReminder", date: "2030-11-25", startsAt: "08:00:00", subjectId }`: the date and start as
  `GET /me/timetable` writes them, so the app can open that class.
- High priority, since Android may hold a normal one back on a sleeping phone, and a time to live of the
  minutes until the class starts, so a phone that comes online later gets no reminder for a class that began.
- The text is English: the API doesn't know the app's language.

**When:** `ClassReminderSender` ticks once a minute. For every student with a lead and at least one device it
takes their classes of today and tomorrow, computed exactly as `GET /me/timetable` computes them
(`TimetableSnapshot.ForStudent`, from the same [timetable cache](#timetable-cache), so nothing on a non-teaching day
or in a break). A class's reminder is due from its start
(Romanian time) minus the lead until the class starts, and goes out at the first tick in that span. A class that
has started gets none. Whether a reminder went out is recorded in the database, not in the process, so a skipped
tick, a restart or a deploy sends the ones still before their class, late, with the minutes actually left. The
same goes for a student who turns reminders on, picks a longer lead or registers a first device after a class's
due time: they get that reminder before the class starts.

**Never twice:** each reminder is recorded in `class_reminders_sent` (student, date, start, subject), in one
statement per tick, just before it goes out, and a recorded one is never sent again.
- Changing the lead after a class's reminder went out sends no second one for that class.
- A grid class and a picked offer of the same subject at the same time are one reminder.
- When the push service certainly didn't take it (unreachable, or it refused the whole request: `RequestFailed`),
  the record is dropped and the next tick tries again while the class hasn't started. A timeout (`TimedOut`) or an
  answer that can't be read (`MalformedResponse`) may hide an accepted message: those are tried again at most twice, and a
  second copy takes the place of the first on the phone (`tag`, `collapseId`; #179).
- From the record to the send, a tick runs to its end even when the API is stopping (a deploy). A crash in
  between loses those reminders rather than sending them twice.
- Records are deleted after 2 days, and with the account.

Tickets, `DeviceNotRegistered` and receipts are handled as for any other send (above). A tick is two statements
when nobody has reminders on, and a handful of small queries otherwise (only the slots of today's and tomorrow's
weekdays), however many students.

**Logs:** one Information line per tick that had reminders due (`Class reminders: 3 due, 3 sent, 0 already
sent, 0 to retry`), counts only, plus the push lines above. With `Reminders__Enabled=false`, one line at startup
says reminders are off.

**What the clients do:** show a picker (off, 5, 10, 15, 30, 60 minutes) filled from `GET /me/reminders`, and save
it with `PUT /me/reminders`. Open the class when a notification with `data.type == "classReminder"` is tapped.
Reminders reach only registered devices (`POST /me/devices`).

## Email sender

The API sends sign-in codes, and the notice to an account's old address after its email is changed (`IEmailSender`,
chosen at startup by `AddCampusPulseEmail`):

- **Resend** when `Email__ResendApiKey` is set: `POST https://api.resend.com/emails` with the key as the bearer, from
  `Email__From`, Reply-To `Email__ReplyTo`, a 15 s timeout. Like Entra and Expo it goes out through the Pi's egress
  proxy, so `api.resend.com` is on [`deploy/pi/egress-allow`](deploy/pi/egress-allow) (installing that line on the Pi
  is a manual step: see [deploy/pi/README.md](deploy/pi/README.md#egress-proxy)). The sender's domain (`campuspulse.thorsp.net` by default)
  must be verified at Resend (its SPF and DKIM records in the DNS), or Resend refuses every email.
- **The log**, in Development without a key: the email's text, code included, is logged at Warning, so a local run
  can sign in without an email account. Never anywhere else.
- **None** otherwise: `POST /auth/email/start` answers 503 `email-unavailable` (the start logs a warning), and UPT
  sign-in still works.

The email is plain text with a minimal HTML copy, in English or Romanian (`language` in the request). It is written not
to look like phishing (#73: Outlook at UPT filed the first version as Junk, `CAT:PHISH`, although SPF, DKIM and DMARC
passed):
- **no code in the subject**: "Your CampusPulse sign-in code" / "Codul tău de conectare CampusPulse" (reconnect and
  add-email have their own code-free subjects);
- **one plain line on who sends it and why**: "You (or someone using your address) asked to sign in to CampusPulse, a
  student-made campus app.", then the code, when it expires (from the code's lifetime), and to ignore it if it wasn't you;
- **never the recipient's organisation**: no "your UPT account" (mail from outside UPT naming UPT reads as
  impersonation); the reconnect email speaks of "the account you use with CampusPulse";
- **one link**, to https://campuspulse.thorsp.net, on the sender's own domain;
- a **Reply-To** that someone reads (`Email__ReplyTo`).

When Resend refuses or can't be reached, or the
sender fails in any other way, the request answers 503 `email-unavailable` and the new code is withdrawn: it doesn't
count against the address's limit and can't be used, and the code it replaced (an earlier email's, still within its 10
minutes) works again. The send isn't tied to the request, so a client that disconnects can't leave a code issued and
counted behind. Logged: `Resend refused an email: HTTP 429, daily_quota_exceeded` (Resend's name for the error), `Resend couldn't be reached:
<exception type>` or `The email sender failed: <exception type>`, never the address, the code or the rest of Resend's answer (which may quote them).
The first two are warnings with event names of their own, for a watch on the log: **`EmailRefused`** and **`EmailProviderUnreachable`** (#267), in the log
files as `"EventId":{"Id":90,"Name":"EmailRefused"}`.

## Campus Virtual

The API keeps each student's Campus Virtual (cv.upt.ro, UPT's Moodle) token and calls Campus Virtual for the apps
(CampusPulse-ro/api#86, Sebastian's decision of 2026-12-07): one connection per account serves every device, browsers
included, and the token never sits on a device. Every endpoint needs an account (404 `account-gone`).

**Connecting.** The client runs Moodle's launch flow (`/admin/tool/mobile/launch.php?service=moodle_mobile_app&passport=…&
urlscheme=campuspulse`; `&oauthsso=6` skips Moodle's login page right after "Continue with UPT"), checks the `siteid` of
the redirect against its passport, and posts what it got:

| Method + path | Request → answer |
|---|---|
| `PUT /me/campus-virtual` | `{ "token": "<base64 payload of campuspulse://token=…, the whole redirect, or the bare token>" }` → **200** `CampusVirtualStatus`. The API checks the token with `core_webservice_get_site_info` and keeps it only when that Moodle account is **the account's linked UPT account**: its own record's email (`core_user_get_users_by_field`, `field=id` with the token's own site user id, nothing else) is the linked UPT identity's email, compared case-insensitively. Only when Moodle gives no email, its username must be the UPT address's local part (cv.upt.ro, measured 2026-12-07: `first.last@student.upt.ro` is `first.last`, and its record's email is that address). **409** `campus-virtual-needs-upt` (no UPT linked: link it first), **409** `campus-virtual-wrong-account`, **422** `campus-virtual-token-invalid` (not a token, or Moodle refuses it). The private token of the payload is dropped at once. Connecting again replaces the stored token; the same token again (Moodle hands out one per student until it expires, shared with the official app) keeps its `connectedAt` |
| `GET /me/campus-virtual` | → **200** `{ "status": "connected", "connected": true, "moodleUser": { "id": 3301, "username": "first.last", "fullName": "Last First" }, "connectedAt": "…", "expiresAt": "…", "refusedAt": null }`, never the token. **`status`**: `connected`; `notConnected` (never, or the student disconnected or unlinked UPT: say "Connect"); `reconnect` (Campus Virtual refused the token, it expired: say "Your access expired, connect again"; `moodleUser` says whose, `refusedAt` when). `connected` is `status == connected`. `expiresAt` is the latest it can expire (first seen + 12 weeks): Moodle doesn't say, and the official app may have made the token earlier. No call to Campus Virtual |
| `DELETE /me/campus-virtual` | → **204**, also when nothing was stored; afterwards `notConnected` (a refusal is forgotten too). The token stays valid on Campus Virtual until it expires: neither an app nor a student can revoke it there |

**What the apps show** (the reads and writes mobile made itself until now, `mobile/src/campusVirtual/`, moved here unchanged
in meaning):

| Method + path | Answer |
|---|---|
| `GET /me/campus-virtual/deadlines?from=&to=` | `[CampusVirtualDeadline]` soonest first (calendar action events: id, names, module, `cmid`, event type, `dueAt`, overdue, url, course, action, and **`extensionDue`** on an assignment's due event: below), `from` default now, `to` default two weeks later, at most a year, at most 50 events. With the assignments that the timeline leaves out while they are ahead and not handed in (#250), on top of the 50: one with only a cut-off date (`eventType` `close`) and one that counts as done without a hand-in (`due`). Their `id` is negative |
| `GET /me/campus-virtual/courses/{courseId}/completion` | `[CampusVirtualCompletion]`: `cmid`, module, `state` (`incomplete`, `complete`, `completePass`, `completeFail`), `tracking` (`none`, `manual`, `automatic`), `done`, `overridden`, `canMarkManually` |
| `PUT /me/campus-virtual/courses/{courseId}/completion/{cmid}` | `{ "done": true }` → the activity's completion, read again. Sent only when a fresh read says `canMarkManually` (manual tracking, not automatic, not set by a teacher): **409** `campus-virtual-not-allowed` otherwise |
| `GET /me/campus-virtual/assignments?courseId=` | `[CampusVirtualAssignment]`: every assignment the student sees (or one course's), with the rules a submission follows: dates, drafts, the statement, the online text's word limit, the files' count, size and types (`unknownTypes`: a type list that can't be checked, so no upload through the API), and **`extensionDue`**: the student's extension, until when they may still submit whatever the due and cut-off dates. Moodle's lists don't give it (not `mod_assign_get_assignments`, not the calendar's events, not the activity overview; `mod_assign_get_user_flags` refuses a student; measured on the lab, #122), and reading every assignment's status would cost a call each and log "feedback viewed" for the graded ones. So the API remembers what the student's own read of the assignment said (the detail, a save, a submit), with the assignment's dates then, in `campus_virtual_assignment_extensions`: null until they have opened it since the extension was granted; a read without one removes it; dropped once the assignment's due or cut-off date changes (on a calendar event, its due date), and with the connection. No Moodle call of its own. The detail's `assignment.extensionDue` is always fresh |
| `GET /me/campus-virtual/courses/{courseId}/assignments/{assignmentId}` | `{ assignment, submission, actions, feedback, gradeState, previousAttempts }`: the rules (also `grading`: `points` out of `maxGrade`, `scale` or `none`), the student's submission (status, `canEdit`, `canSubmit`, locked, graded, the text as plain text, `textHasEmbeddedFiles`, `textHasFormatting` (more than paragraphs and line breaks: changing the text saves it without them, so say so first; sent as it was read, or not at all, it keeps them), the files) and what they may do now (`edit`, `submitForGrading`, `reason`: `notOpen`, `closed`, `submitted`, `locked`, `nothingToSubmit`, `notAllowed`). **`feedback`** (null when Campus Virtual shows the student none: not graded yet, or the grade hidden or not released): `grade`, Moodle's own text (`7,25 / 10,00`, a scale's item such as `Admis`; for a reopened assignment the gradebook's, the last graded attempt's); `gradeValue`, its raw numbers as the course's grades give them (`grade`, `min`, `max`, `percentage`, and `text` for a scale's item; null when the grade report doesn't show them); `gradedAt`; `commentsHtml` (sanitised, its images through the file proxy); `annotatedPdf`, the teacher's notes drawn on the submission (the PDF Moodle makes when they save a grade with annotations; null when they made none, also when they only opened the annotator); `files`, the feedback files; `other`, any feedback plugin the API has no name for (its name, sanitised text and files). **`gradeState`** (#110): `graded` (the feedback is shown), `notReleased` (graded, but Moodle shows the student no grade yet: a marking workflow not released, or the grade hidden in the gradebook, maybe until a date; `feedback` is null), `inMarking` (a marking workflow: being marked or reviewed), `notGraded`. **`previousAttempts`**: a reopened assignment's earlier attempts, newest first: `number`, `status`, what was handed in (`text`, `files`) and that attempt's own `feedback` (its `gradeValue` from the attempt's record: points only). Every file is a file reference (below). When Moodle shows a grade, the course's grade report is read too (one more call). Reading a graded assignment logs "feedback viewed" on Campus Virtual, as opening it there does **Group assignments** (`assignment.groupWork`): `submission` is the group's, with `submission.group` (its name; `isDefault`: the student is in no group or in several, so they hand in with everyone else who is; `waitingFor` members still to submit; `submittedByYou`). They are changed on Campus Virtual only (`needsCampusVirtual`): its web service would save over a teammate's work saved a moment before |
| `PUT /me/campus-virtual/courses/{courseId}/assignments/{assignmentId}/submission` | `multipart/form-data`, the fields first: `text` (the new online text; absent: unchanged), `acceptStatement`, `modifiedAt` (`submission.modifiedAt` as the client showed it when the student confirmed, empty when it was null: when the submission isn't that version any more, nothing is sent, **409** `campus-virtual-submission-changed`, read it again), `keep` (JSON `["<fileId>", …]`: submitted files to keep, by their `fileId` in the submission's `files`), `files` (JSON `[{ "name": "report.pdf", "bytes": 12345 }]`: the new files; with `keep` or `files` the submitted files become exactly the kept and the new ones; with neither: unchanged; a save may not leave the submission with no file and no text, which Moodle refuses: **400** `empty`), then one `file` part per entry, in order, of exactly its bytes. → the assignment read again (its files with their `fileId`). Saves of one submission take turns, and one with files reads it again just before saving: changed meanwhile, the same **409**. Any other content type: **400** `invalid-request` |
| `POST /me/campus-virtual/courses/{courseId}/assignments/{assignmentId}/submission/submit-for-grading` | `{ "confirm": true, "acceptStatement": true, "modifiedAt": "…" }` (`confirm`: send `true`; `false` is **400** `confirm`, and leaving it out will be too once both apps send it, #172; `modifiedAt` optional: the draft the student confirmed on, else **409** `campus-virtual-submission-changed`) → the assignment read again. After it the student can't change the submission: clients confirm twice |

**Courses** (the courses list, the course page and what opens from it):

| Method + path | Answer |
|---|---|
| `GET /me/campus-virtual/courses?fresh=` | `{ academicYear, semester, studentYear, groups }`: the courses in the order the app shows them. `groups[].kind`: `yourYear` (one group per semester, `semesterState` `current` / `upcoming` / `earlier`), `otherYear` (a year the student is also in, nearest first), `faculty` (news, consultations, practice, thesis: no year), `past` (courses CampusPulse kept, by academic year). A course: ids and names, `code` (from UPT's short name `S1-L-AC-CTIEN4-O-SVV`: year, semester, level, faculty, programme, sub-group, elective, subject code; else the year from the category `L-AC-CTIEN-4`), `access` (`active` or `history`), staff names, Campus Virtual's `progress`, `nextDueAt` and `dueCount` (14 days), `newCount` (changed since the last visit), `counts` (null until the poller counted them: `assignments` and `handedIn`, from the course's activity overview (each assignment's submission status: a draft or a reopened one isn't handed in; #112); `quizzes` and `attempted`, from the grade report: a submission date or a grade; `countedAt`), `cvUrl`. **The student's year** is their profile's cohort code (`institution` `l_ac_ctien_2023` = year 4 in 2026-2027), unless their courses clearly say another (a repeated year); semester 1 runs from September to February. Within a group, the courses of the student's timetable come first, in the order of their next classes. `fresh=false`, for a screen that opens: with the courses as read in the last 10 minutes ([kept](#kept-courses)); without it, or `true` (pull to refresh), all read again |
| `GET /me/campus-virtual/courses/{courseId}` | the header (names, code, category, start, summary, image) and `staff[]`: Campus Virtual's course contacts with `roles` from the student's timetable (`lecture`, `lab`, `seminar`, `project`: only when exactly one person matches that class's teacher by surname and initial; never a guess), `canMessage`, `requiresContact`, `online` (only when they show it), `photo` |
| `GET /me/campus-virtual/courses/{courseId}/contents` | `{ mode, parts, sections }`. **Mode** `parts` when a section names the course part (lecture, course, curs) and another a lab, seminar or project (8 of 12 UPT courses), or while a section has the student's re-tag: every item gets a `part` (`info` for section 0, `course`, `lab`, `seminar`, `project`, `exam`, `other`) from the student's re-tag of its section, its own name when that clearly says another part ("Lab 1 assignment" in "Course 1": `movedFrom` names the section), its section's name, or nothing (`other`, never hidden; `parts` counts each). `weeks` (sections named after weeks or dates): the teacher's order and a `kindChip` per item from its name. `plain` otherwise. Moodle 5 **subsections** come nested at their item (`subsection`). Hidden sections and items are left out; restricted ones stay with `available: false` and the `restriction` in plain text. Items carry `files` (file references, below), `link` for URLs (domain, service: `youtube`, `sharepoint`, `onedrive`…, YouTube's embed address; only `http` and `https`, as every address from Campus Virtual that goes out as a link of its own (`WebAddress`): anything else, a teacher's `mailto:` too, has its name only, on purpose; inside a text a `mailto:` stays a link), `html` for labels, `done` where completion is tracked, `dates`, `isNew` (added or changed since the last visit), `cvUrl` (the activity itself on Campus Virtual) |
| `PUT /me/campus-virtual/courses/{courseId}/section-parts` | `{ "parts": { "<sectionId>": "lab" } }`: the student's re-tags, replacing the earlier ones (`{}` resets). Kept on our server only (mobile and web follow), never sent to Campus Virtual. **400** for a section id that isn't a number or the part `info` |
| `POST /me/campus-virtual/courses/{courseId}/visits` | **204**: the student left the course page now; items and grades that change after it are `isNew` |
| `GET /me/campus-virtual/courses/{courseId}/grades` | `{ available, categories, courseTotal }`: Campus Virtual's raw numbers (`grade`, `min`, `max`, `percentage`), never its localised strings, and `text`: Moodle's own text for the grade when the item isn't graded in numbers (a scale's item such as `Admis`, a letter; show it instead of the numbers, which are the item's position: "2 / 2"; null for points; #110); categories with their names and subtotals; feedback as clean HTML; `isNew` since the last visit; hidden items left out. `courseTotal` may not count everything (UPT's records hold the final grade): show it last. `available: false` for a course that shows students no grades |
| `GET /me/campus-virtual/activities/{cmid}` | any activity: its course, kind, name, availability, dates, description, and what the API can show of it: a page's HTML (`pageHtml`), a file's or folder's `files`, a link, a label. Assignments, quizzes, forums have endpoints of their own; the rest opens on Campus Virtual (`cvUrl`) |
| `GET /me/campus-virtual/search?q=&course=` | the names CampusPulse kept (courses, sections, activities, files) and labels' text, every word a prefix, diacritics and case ignored ("masurari" finds "Măsurări"); at most 50, `more` when there were more. No call to Campus Virtual: a course is searchable once its page was opened |
| `GET /me/campus-virtual/history`, `GET …/history/{courseId}` | the courses Campus Virtual no longer gives (UPT unenrols past years in the autumn) that CampusPulse kept: their structure and the student's grades, read-only. Files open only if the device saved them |
| `DELETE /me/campus-virtual/history/{courseId}`, `DELETE /me/campus-virtual/history` | **204**: deletes what CampusPulse kept (a course still enrolled is kept again the next time its page opens) |
| `GET /me/campus-virtual/files/{fileId}` | the file's bytes, streamed from Campus Virtual: `Range` (206), `If-None-Match` (304), `ETag`, `Last-Modified`; shown (`inline`) only when a browser shows it without running anything: pictures, sound, film, PDF, plain text, CSV, JSON; a web page, code or XML goes as `text/plain`, everything else (an SVG too, which an `<img>` still draws) as an attachment (`FileAnswers`, #240); `?download=true` always as an attachment with its own type; its name from Campus Virtual's listing (UTF-8 `filename*`); `private, no-store` (keep copies in the client, ask with the `ETag`). **404** for a file id the student wasn't given |
| `POST /me/campus-virtual/files/{fileId}/link` | `{ fileId, url, expiresAt }`: a **file link**, `/campus-virtual/files/{fileId}?user=…&exp=…&sig=…` (relative to the API), that works **without a bearer** for `CampusVirtual__FileLinkMinutes` (10), for where a page can't attach a token: `<img>`, `<video>` (seeking), pdf.js, a download (add `&download=true`). **404** for a file id the student wasn't given |
| `POST /me/campus-virtual/files/links` | `{ "fileIds": [...] }` (1 to 100) → `{ links: [...] }`: the same for many files in one request (a page's images, a folder); ids the student wasn't given are left out. One request instead of one write each (the `Writes` bucket is 30 a minute) |
| `GET /campus-virtual/files/{fileId}?user=&exp=&sig=` | no bearer: the file, as the route above serves it, with the same student's connection. **404** for a link this server didn't sign or one altered (student, file, expiry or signature), **403** `campus-virtual-link-expired` past `exp` (ask for a new one). Counted as the link's student (below) |

A course Campus Virtual no longer gives answers **410** `campus-virtual-no-access` with `historyAvailable`. **Files:** every
file a response names (course files, folder files, a page's or a label's images, staff photos, the course image) is
registered for that student and given an opaque `fileId` (`{ fileId, name, mimeType, size, modifiedAt }`); HTML points
at `/me/campus-virtual/files/{fileId}` (relative: fetch it from the API with the bearer). The proxy serves a file only to
a student whose own listing named it, only from Campus Virtual's own `/webservice/pluginfile.php` (never another host:
the token goes with the request; bare `/pluginfile.php` URLs in HTML are rewritten), and checks Campus Virtual's answer
(a refused token comes as HTTP 200 JSON). The token travels in the query string, as Moodle wants it; the Moodle client
logs no URLs (its HTTP client has no loggers; a test reads every log line down to Trace). **File links** carry
`sig`, an HMAC-SHA256 over the account id (`user`), the file id and `exp` with a key derived (HKDF) from the Campus
Virtual key file, checked in constant time, before the database is asked anything: a link signed with an older key works
while that key is in the file. The rate limiter checks it too, so a link whose signature holds counts as its student
(their `SignedIn` and `CampusVirtualFiles` buckets, shared with their bearer requests: a class behind one campus address
shares nothing), and one whose signature fails only against its address's `Anonymous` bucket. The request log
has paths only, never query strings, so `sig` isn't logged by the API (nginx's access log has it until it expires).
A file answer carries the API's headers like any other (`default-src 'none'` CSP, `nosniff`, `no-referrer`), so an
HTML or SVG file opened from a link runs nothing. Campus Virtual's HTML
(labels, pages, summaries, feedback) is sanitised (no scripts, event handlers, frames, forms or `javascript:` links, no
`position` or `z-index`; a finished attempt's question keeps its disabled fields). **A client holds it in a block of its own with
`contain: paint`** (or the same of its platform), so that it ends where its place on the screen ends. An answer of Campus Virtual's that names no
file (`Content-Disposition`) is never taken as one: 502 `campus-virtual-unavailable`.

What a client gets of one text has bounds, far beyond any recorded one: a cell covers at most 50 columns and 1,000 rows, elements lie at most 50 deep (what
is deeper stays, as text), and after 5,000 elements (463 is the most recorded) it ends with a sentence of its own, in English and Romanian, that the rest is
on Campus Virtual. A text with over 100 formatting tags open at once, never closed, keeps its words and loses that formatting.

<a id="office-previews"></a>**Office previews and the student's own files as PDF** (`DocumentConversions`, UX spec 04
§4.3 and 05 §5.5; his decision of 2026-12-07): a sandboxed LibreOffice on the Pi turns office files into PDFs, one file
at a time ([`deploy/pi/README.md`](deploy/pi/README.md) → Document converter), so every client shows them with the
same PDF viewer:

| Method + path | Answer |
|---|---|
| `POST /me/campus-virtual/files/{fileId}/preview` | asks for the preview of a file the student was given (any of `pptx`, `ppt`, `odp`, `docx`, `doc`, `odt`, `rtf`, `xlsx`, `xls`, `ods`, by its name). Idempotent: **200** `{ state: "ready" }` when there is one, else **202** `{ state: "queued", position }` (`position`: how many files are ahead) or `{ state: "converting" }`, with `Retry-After` |
| `GET /me/campus-virtual/files/{fileId}/preview` | the PDF when ready: inline, its name the file's with `.pdf` (UTF-8 `filename*`), `Range` (206; pdf.js reads it in ranges), `ETag` / `If-None-Match`, `Last-Modified`, `private, no-store`. Else 202 as above, or **404** when no preview was asked for (POST first; also after a job that was dropped, so POST again on a 404) |
| `POST /me/campus-virtual/files/{fileId}/preview/link` | `{ fileId, url, expiresAt }`: a **preview link**, `/campus-virtual/files/{fileId}/preview?user=…&exp=…&sig=…` (relative to the API), that works **without a bearer** for `CampusVirtual__FileLinkMinutes` (10), signed and counted as file links are (above): one path for pdf.js on the web and a native viewer on mobile. It answers what the GET above answers, so ask with the POST first and open the link once it is `ready`. **404** for a file the student wasn't given; through the link, 404 for an altered one and 403 `campus-virtual-link-expired` past `exp` |
| `POST /me/campus-virtual/conversions` | `multipart/form-data`, `target` = `pdf` (optional) then one `file` part: the student's own `docx`, `doc`, `odt`, `rtf`, `pptx`, `ppt` or `odp` (spreadsheets aren't handed in as PDFs), at most 50 MiB, to hand in as a PDF. **202** `{ state, position, id, name, expiresAt }`: `name` is the file's with `.pdf` |
| `GET /me/campus-virtual/conversions/{id}` | its PDF when ready (as the preview's, named `name`), else 202. **404** for another account's id, or past `expiresAt` (24 hours after the upload) |

Each answer can also be a problem with a `reason`:
- **422** `conversion-unsupported`: `type`; `tooBig` (over 50 MiB); `passwordProtected` (an encrypted document, found
  before LibreOffice sees it).
- **422** `conversion-failed`: `load`, `crash`, `timeout` (LibreOffice couldn't, or was killed at its memory or time
  limit): offer the download instead. Tried again once LibreOffice is upgraded or a part of it added; `crash` and
  `timeout` also after a day, because a busy server causes them too.
- **429** `conversion-limit` with `Retry-After`: `pending` (the student already has 5 files waiting, previews and their
  own), `kept` (10 of their own files kept: until the oldest expires).
- **503** `conversion-unavailable`: `off` (the converter isn't running), `busy` (it stayed busy with the other
  environment's files for minutes), `source` (Campus Virtual didn't give the file), `error` (ours: the database, the
  disk), `full` (every student's own files together take the room allowed). Asking again later starts afresh.

A problem comes from the POST or from a poll. The four routes are in the files bucket (`CampusVirtualFiles`, 120 a
minute): poll at `Retry-After`. A preview is usually ready a few seconds after its turn comes (on the Pi, in the
converter's sandbox, a pptx takes about 1 s while LibreOffice's files are in memory, 3 s without, and up to 10 to 20 s
when the Pi is busy).

**What it keeps** (`document_previews`, `campus_virtual_file_contents`, `document_conversions`; PDFs in
`Converter__CacheDirectory`, which no backup copies):
- **A preview is made once per file content** and shared: the worker fetches the file with the asking student's own
  connection, hashes it (SHA-256) while it streams, and remembers which content that file's URL, modified time and size
  are. A content already converted (or failed as above, or password-protected) isn't converted again,
  whoever asks. Content and type (the extension) together: a copy under another extension has a preview of its own. **A file linked in a text** (a description, a page, a post) has no modified time: what it held is remembered
  per student and trusted for 10 minutes, then fetched again when its preview is asked for (POST), so a file replaced under
  the same name shows; a client keeps its own copy no longer than that either. A student reaches a preview only through their own file id (the file proxy's check), so a PDF is
  shown only to students whose own course listing names that file; the hash is never shown (the `ETag` is per student).
  Past `Converter__CacheMaxBytes` the least recently opened previews go (their row and their PDF) until the cache is
  under 90 % of it.
- **The preview of a student's own file on Campus Virtual** (a hand-in, its feedback, an attachment of a quiz answer: whatever isn't
  a course's, by the address) goes after 24 hours and with the account. One whose content a course has too is the course's.
- **A student's own file** sent to be converted is streamed to the cache (never held in memory), converted for them alone (the source is
  deleted once converted) and its PDF at `expiresAt`. Nothing of it is shared or matched with other files. Deleting the
  account deletes its jobs, and the cleaning (every 10 minutes) deletes their files.
- **Jobs** (`document_conversions`, under the account: deleting it deletes them) hold the file's name, type and size
  until done: a preview's job goes once its outcome is kept (a passing failure stays 5 minutes as the answer), an
  upload's at its expiry. A job never stays converting: one that fails on our side ends `unavailable` (`error`), and the
  cleaning ends any still converting after 15 minutes (a restart queues them again). The log has counts, types, sizes and
  outcomes, never a name or content (`Conversion (preview, pptx, 11758 B): ready in 2.9 s`).
- **Leftovers:** a PDF in the cache without its row (its account deleted, or the process stopped between the two) goes after an hour, so the
  cap counts everything kept; so does work left by a stopped process.
- **The converter** takes one file at a time for both environments; each conversion is a fresh LibreOffice with its own
  throwaway profile and macros off, without network, under a memory, CPU and time limit. A job that finds it busy waits
  its turn again (up to 5 minutes), keeping the file it fetched. One student's files can't hold up everyone's: at most 5
  of theirs wait at once.

**Forums and announcements** (`CampusVirtualForums`):

| Endpoint | Answers |
|---|---|
| `GET /me/campus-virtual/forums/{cmid}` | `kind` (`news`, `general`, `qAndA`, `single`, `eachUser`, `blog`, `social`), intro, what the student may do now (`canStartDiscussion` from Moodle's own `can_add_discussion`, `canReply`, `canAttach`), `maxAttachments`, `maxBytes` (null: the course's limit), due and cut-off dates, `tracked`, `byEmail` (forced subscription), the completion rule, `groups` the student may post to (forums with groups) |
| `GET …/forums/{cmid}/discussions?page=` | 20 a page, pinned first, then the latest post: names, starter (photo as a file reference), replies, `unread` (Moodle's count, when it tracks the forum), `isNew`, pinned, locked, attachment, `canReply`; `more` when the next page may have more |
| `POST …/forums/{cmid}/discussions` | multipart `subject`, `message`, `groupId` (forums with groups), `files` + `file` parts: a new discussion. **409** when Moodle says no (news forums, single and each-user rules, cut-off), **400** (`subject`, `empty`, `noAttachments`, `tooMany`, `tooBig`, `group`) before anything is uploaded. Answers the discussion |
| `GET /me/campus-virtual/discussions/{discussionId}` | the posts, oldest first: subject, sanitised HTML (images and links to Campus Virtual's files through the file proxy), author (photo, **`authorIsStaff`** for the course's teaching staff), `own`, `isNew`, attachments as file references, `canReply`/`canEdit`/`canDelete`; `mustPostToSeeReplies` (a Q&A forum before the student posted), the forum's attachment limits, `newCount`. **Opening it marks it read** (below) |
| `POST /me/campus-virtual/posts/{postId}/replies` | multipart as above (no `groupId`; `subject` defaults to Moodle's reply subject, in the student's language), when the post's own `reply` capability says yes |
| `PATCH /me/campus-virtual/posts/{postId}` | `{ message, subject? }`: edits the student's own post while Moodle's editing time lasts (its `edit` capability) |
| `DELETE /me/campus-virtual/posts/{postId}` | deletes it while Moodle allows (`delete`); a discussion's first post takes the discussion: `discussionDeleted` |
| `GET /me/campus-virtual/announcements?course=&fresh=` | every news forum's latest 20 discussions of the student's courses (courses that ended over 30 days ago are left out), newest first, at most 50: course, subject, a plain-text excerpt, author, `isNew`; `courses` with announcements and their new counts (the filter). `asOf`: when they were read. `hasOlder`: Campus Virtual has older ones than those listed, of the courses asked for (#257). `fresh=false`, for a screen that opens: the [last read copy](#kept-announcements), the poller's mostly; without it, or `true` (pull to refresh), read now |
| `POST /me/campus-virtual/announcements/read?course=` | "Mark all as read": the feed's announcements, in CampusPulse and on Campus Virtual where Moodle tracks them. Answers the feed |

A message is plain text (one paragraph per line) or the composer's simple HTML (paragraphs, line breaks, bold, italic,
lists, links, code, quotes; anything else is dropped before it goes out). **Read state:** where Moodle tracks a forum's
read posts for the student (`tracked`), its own unread state is used, and opening a discussion marks it read on Campus
Virtual: `mod_forum_get_discussion_posts` does it as it answers (Sebastian's decision: opening marks read; no `_view_`
call). Moodle doesn't track by default, so CampusPulse also keeps when each discussion was last opened: anything posted
or changed after that, or after the student connected Campus Virtual for one never opened, is new (never the student's
own). Nothing else reads a discussion's posts.

**Choices and lab slots** (`CampusVirtualChoices`; Moodle's choice and the group-choice plugin UPT uses for lab slots):

| Endpoint | Answers |
|---|---|
| `GET /me/campus-virtual/choices/{cmid}` | `kind` (`choice`, `group`), window and `state` (`open`, `notOpen`, `closed`), `allowMultiple` (null for a group choice: one group is joined) and `allowUpdate` (whether the answer can be changed or withdrawn later; `null` for a group choice when Campus Virtual didn't say: treat it as "maybe final" and confirm twice, as for `false`), options (`capacity`, `taken`, `full`, `chosen`, the group, the **`slot`** its name gives: weekday and time, English or Romanian, and **`clashes`**: the student's classes of other courses at that time in the next two weeks of their timetable), `canAnswer`, `canRemove` and `reason`; `watched`: the student asked to be told when it opens ([watches](#watches)) |
| `PUT /me/campus-virtual/choices/{cmid}/answer` | `{ optionIds }`: answers (a group choice: joins that course group), checked against a fresh read: open, the choice's options, not full, one unless multiple answers are allowed (always one for a group choice), changeable. **409** `campus-virtual-choice-full` (`optionId`) when the place went first, **409** `campus-virtual-not-allowed` (`reason`), **400** (`empty`, `tooMany`, `option`). Answers the choice |
| `DELETE …/choices/{cmid}/answer` | withdraws the answer (leaves the group) while open and changeable |
| `GET /me/campus-virtual/signups?course=&fresh=` | the open and upcoming choices and group choices of the student's current courses, open ones first (soonest closing), with the student's answer; each with `watched` (a `signupOpens` watch of the student's). `asOf`: when they were read; `fresh=false`, for a screen that opens: as read in the last 10 minutes ([kept](#kept-courses)) |

<a id="watches"></a>**Watches: "Remind me" when it opens** (`CampusVirtualWatches`, #99; UX spec 09 §9.1, 06 §6.2): a sign-up
(a choice or group choice, the lab slots) or a quiz that hasn't opened yet.

| Endpoint | Answers |
|---|---|
| `GET /me/campus-virtual/watches` | `{ items }`, the soonest opening first: `kind` (`signupOpens`, `quizOpens`), `cmid`, `courseId`, `courseName`, `name`, `opensAt` (as last read: a moved opening is followed), `closesAt`, `createdAt`, `notifiedAt` (it opened and the student was told; listed a day more), `accessEndsAt` (only when the access to Campus Virtual ends before the opening: without connecting again after that day, the notice won't come; say so). No call to Campus Virtual |
| `POST /me/campus-virtual/watches` | `{ cmid, kind }`: watches it, after a fresh read says it is the student's, of that kind (a quiz for `quizOpens`, a choice or group choice for `signupOpens`) and opens later. **200** the watch (again: the same one); **404** not the student's or not of that kind; **409** `campus-virtual-watch-refused` with `reason`: `open` (open already, or no opening time: nothing to wait for), `closed`, `limit` (50 watched); **400** for no `cmid` or an unknown `kind` |
| `DELETE /me/campus-virtual/watches?cmid=&kind=` | **204**, also when it wasn't watched; **400** without both. No call to Campus Virtual |

What the student is told (the inbox and a push, kinds below; `target` opens the activity's panel):
- **quizOpens**, 10 minutes before (when the watch was made before that): "`<quiz>` opens in 10 min, at 10:00"; and at
  the opening: "`<quiz>` is open, closes 10:15". Title: the course.
- **signupOpens**, at the opening: "`<name>`: open now. 4 places" (the free places, when every option has a limit).
- **A quiz the student didn't watch** (#101): every 6 hours the poller looks at the quizzes of the student's current
  courses (one call) and follows those that open within a week on its own; 10 minutes before one opens it puts
  "`<quiz>` opens in 10 min, at 10:00" (`quizOpens`) in the inbox, **never pushed**, and nothing more. These are no
  watches of the student's: not in `GET /watches`, not `watched`; watching one makes it theirs (told as above, pushed).
  With `reminders` off none are followed or told.

The poller reads a watch only when it is due: 10 minutes before a quiz opens, at the opening, and every 6 hours before
that in case the teacher moved it, never twice within a minute; on a timer of its own (every 10 s, `WatchTickSeconds`), 4
students at once and 20 watches a round (`MaxWatchesPerTick`), round after round while more are due, its calls ahead of the
other checks: a poll that takes long doesn't hold up an opening. A moved opening reschedules it (and a quiz's "soon" goes again for the new
time); an activity that closed, or that Campus Virtual no longer shows the student, ends its watch without a notice.
Each notice is once (its source key names the activity and the opening), saved together with the watch's new state,
and the watch changes only once everything for its notice was read (a sign-up's places that can't be read leave them
out of the notice). A watch Campus Virtual can't be read for waits a minute without holding up the others; a student
whose connection Campus Virtual refused is skipped, and a watch still untold a day after its opening goes.
Table `campus_virtual_watches`, under the Campus Virtual connection: disconnecting drops them.

**Submission comments** (the channel with the teacher on every UPT assignment):

| Endpoint | Answers |
|---|---|
| `GET /me/campus-virtual/courses/{courseId}/assignments/{assignmentId}/comments` | every comment on the student's submission, oldest first: author, `own`, sanitised HTML, time, `canDelete`; `canPost`; `available: false` before there is a submission |
| `POST …/comments` | `{ text }` (plain, 1 to 10 000 characters), when Moodle says the student may post. Clients send it without a confirmation dialog: the Send button names who reads it (Sebastian's chat decision) |
| `DELETE …/comments/{commentId}` | deletes one of the student's own, when Moodle marks it deletable |

**Quizzes** (`CampusVirtualQuizzes`, UX spec 06: the panel and the review; reads only, never a `*_view_*` function, so no
view is logged and no completion changes; the attempt itself is below):

| Endpoint | Answers |
|---|---|
| `GET /me/campus-virtual/quizzes/{cmid}` | name, intro, `opensAt`/`closesAt`, `state` (`notOpen`, `open`, `closed`), `maxGrade`; `rules` as codes (`timeLimitSeconds`, `attemptsAllowed` (0 = unlimited), `password`, `secureWindow`, `safeExamBrowser`, `sequential`, `questionsPerPage`, `overdue` (`autoSubmit`, `gracePeriod` + `graceSeconds`, `autoAbandon`), `behaviour`; null where Moodle hides the setting, as it does while a quiz is closed: nothing is guessed); **`attemptMode`** `inApp` or `campusVirtual` with `reason`: `secureWindow` (only where the server keeps those on Campus Virtual, below), `safeExamBrowser`, `unsupportedTypes` (+ `unsupportedTypes`: the types the app won't draw, today the two drag-onto-an-image ones) or `notInAppYet` (an access rule the app doesn't handle, such as an IP address restriction, which Moodle would check against the API's address; or certainty-based marking); `canStart` and Moodle's `preventReasons` and `accessRules` (its own sentences, in the student's language); **`attemptEnds`** (always true: this API keeps an attempt's last answers, [below](#quiz-end)); `attempts` (number, state `inProgress`/`overdue`/`finished`/`abandoned`, times, of an open one `endsAt` and `handIn` (only its hand-in can go out now), `grade` when Moodle shows it, **`reviewAvailable`** now (null: unknown, the quiz's review settings are hidden) and `reviewOpensAt`); `bestGrade` and the teacher's `overallFeedbackHtml` for it; `cvUrl`, the quiz's page on Campus Virtual, where an attempt not taken in the app is; **`restrictions`** (`secureWindow`, `openBook`): what the client enforces during an in-app attempt (below); `watched`: the student asked to be told when it opens (a `quizOpens` watch) |
| `GET …/quizzes/{cmid}/attempts/{attemptId}/review` | a finished attempt as its review options allow: per question `slot`, `number` ("i" for a description), `type`, `page`, `state` (`correct`, `partial`, `incorrect`, `needsGrading`, `answered`, `notAnswered`, `info`), `mark`/`maxMark`, `questionHtml`, the student's **`response`** as data (`kind`: `oneChoice`/`severalChoices` with `choices` (label, html, selected, correct), `text` (+ `unit`), `essay` (`essayHtml`), `matching` (`matches`: stem, options, chosen, correct), `ordering` (`order`), `none` for a description, or `html`: Moodle's own formulation, sanitised and read-only, for a type the app doesn't draw yet), `feedbackHtml`, `rightAnswerHtml` when shown, `files` (essay attachments, through the file proxy). **409** `campus-virtual-review-unavailable` when the review isn't open; 404 for another quiz's attempt |

Where an attempt is taken (Sebastian's decision, 2026-12-15, #118): **a secure-window quiz (every UPT quiz today,
`quizaccess_securewindow` in the access rules, which Moodle lists even while it hides the settings) is taken in the app**,
and the quiz read says `restrictions.secureWindow: true` so the client enforces Moodle's own secure-window rules
(`mod/quiz/module.js`, `M.mod_quiz.secure_window`): no context menu, no text selection or dragging, no cut, copy or paste
(the keys too: Ctrl/⌘+C, V, X), the page hidden when printed; Moodle never stopped switching windows, and its rule never
refuses an attempt, so the web service starts one as for any quiz. `CampusVirtual__SecureWindowQuizzes=CampusVirtual`
keeps them on Campus Virtual instead (reason `secureWindow`), and `CampusVirtual__QuizOpenBook=true` is an "open book" mode
that lifts the client's restrictions (`restrictions: { secureWindow: false, openBook: true }`); both are
`CampusVirtualQuizPolicy`, the place for them if an admin section comes. Safe Exam Browser, a question type the app doesn't
draw and an access rule it doesn't handle keep the attempt on Campus Virtual whatever the policy. Whether a review is open is Moodle's rule: the quiz's `reviewattempt` bits for right after the
attempt (2 minutes), later while open, and after close. Question HTML is read with AngleSharp: Moodle's scripts, flag
controls, hidden fields (with the session key) and icons never reach a client; images and links go through the file
proxy, bare `/pluginfile.php/` ones (quiz HTML has them) through the web service one.

**The in-app attempt** (`CampusVirtualQuizAttempts`, UX spec 06 §6.4; only for `attemptMode: inApp`, else 409
`campus-virtual-quiz-not-in-app`), under `/me/campus-virtual/quizzes/{cmid}/attempts`:

| Endpoint | Does |
|---|---|
| `POST …/attempts` `{ password?, confirm }` | starts an attempt, or continues the one in progress (`new` says which), and answers its current page. Refused before anything is sent when Moodle says no attempt may start (409 `campus-virtual-quiz-not-allowed`, `refusal: cannotStart`, Moodle's `preventReasons`) and when the quiz has a password and none came (409 `campus-virtual-quiz-password-needed`); a password Moodle refuses is 422 `campus-virtual-quiz-password-wrong`, nothing started. **A new attempt needs `confirm: true`**: it starts the timer and uses one of the quiz's attempts (UPT's often allow one), so the client sets it once the student confirmed (twice for the last attempt); without it, 400 `campus-virtual-invalid-input` (`confirm`) and nothing is sent. Continuing the attempt in progress needs none |
| `GET …/attempts/{attemptId}?page=` | a page (absent: the current one): `attempt` (state, `startedAt`, **`endsAt`** (Moodle's deadline: the time limit or the close), `graceEndsAt` while `overdue`, `timed`, `overdue` rule, `sequential`, `pageCount`, `currentPage`, **`serverTime`**: time the timer by it), `page`, `nextPage`, and the **questions as typed data** (below). In its grace period an attempt has no questions: it can only be submitted |
| `PUT …/attempts/{attemptId}/answers` `{ answers }` | autosave (nothing graded): each answer `{ slot, sequenceCheck, savedAt?, typedAt?, …by kind }` checked against a fresh read of its question; the pages read again and returned |
| `POST …/attempts/{attemptId}/pages/{page}` `{ answers? }` | a sequential quiz: the current page's answers submitted and the attempt moved to `page`, the next one (`mod_quiz_view_attempt`, the one `*_view_*` call allowed); never back, never skipping (409 `notThisPage`), never in a free quiz (`notSequential`) |
| `POST …/attempts/{attemptId}/check` `{ answer }`, `…/try-again` `{ slot, sequenceCheck }` | interactive and immediate feedback: Check (the answer graded: `state`, `mark`, `feedbackHtml`, `rightAnswerHtml`, `triesLeft`, `canTryAgain`), Try again. No confirmation: checking is answering |
| `PUT …/attempts/{attemptId}/flags/{slot}` `{ flagged }` | the student's own marker, through `core_question_update_flag` with the checksum Moodle put in the question's HTML (never a `:flagged` field in a save) |
| `PUT …/attempts/{attemptId}/attachments/{slot}` (multipart: `sequenceCheck`, `text?`, `typedAt?`, `keep`, `files`, then `file` parts) | an essay's attachments become exactly the kept and the new files, checked against the essay's rules (count, types, size: Moodle doesn't), copied and streamed into a new draft area, saved with the essay's text, read again |
| `GET …/attempts/{attemptId}/summary` | every question's state and flag (the map), `notAnswered`, `flagged`; also in the grace period |
| `POST …/attempts/{attemptId}/finish` `{ confirm, timeUp?, answers?, filesKept? }` | **irreversible**: only with `confirm: true`, set by the client after its second confirmation (400 `campus-virtual-invalid-input`, `confirm`, without), or `timeUp: true` once Moodle's deadline has passed (409 `timeNotUp` with `endsAt` before, and when Moodle keeps the attempt going): then the quiz's overdue rule decides (submitted; a grace period begun, `overdue`; not counted). Both together submit it. The last answers go in the same call. Answers the attempt's state, never `inProgress`, the quiz panel read again and `leftOut`, always: the slots of the answers and files that didn't get in. An attempt already finished answers its result and sends nothing. At the end of the time: [below](#quiz-end) |

**Questions** (`QuizQuestionHtml`): Moodle's question HTML becomes `html` (the question's text, sanitised, with a
`<span data-cp-gap="…">` where a gap sits; images through the file proxy) and `input`, by `kind`: `oneChoice` /
`severalChoices` (`options`: value, label as numbered ("a.", "1.", empty without numbering; Moodle's `ERR`, its mark
for a numbering style it doesn't know, counts as none, here and in the review), html, selected, correct and per-choice
feedback after a Check; `canClear`), `text` (short answer, numerical, calculated: `text`, `size`, `inline`, `units`/`unit`/`unitsBefore`), `essay`
(`format` editor/plain/monospaced/none, the text, word limits, lines, `attachments` rules and `files`; `textHasEmbeddedFiles`:
images pasted on Campus Virtual, which a save from here would lose, so its text changes there only), `matching` (`stems`
choosing from `options`), `ordering` (`items` in their current order, `horizontal`), `gaps` (cloze, select missing words,
drag into text: each gap a text, select, radio or checkbox group, or a drop place taking `dragChoices` of its group), or
`none` (a description). An answer carries `choice`, `choices`, `text` + `unit`, `parts` (stem or gap id → values) or
`order`, and replaces the question's whole response. The API builds Moodle's fields from a fresh read (lab fixtures
`quiz-questions/`): every value one of the question's own, the question's sequence check (a question saved elsewhere since,
by its `sequenceCheck` or the `savedAt` the answer sends back, is 409 `campus-virtual-quiz-changed`; Moodle's own saves are
last-writer-wins), an essay's draft areas (without them Moodle drops its text and attachments). Field names, sequence checks'
form fields, flag checksums, session keys, scripts and file pickers never reach a client. A sequential quiz takes answers
for its current page only (Moodle's save would take any page).

<a id="quiz-end"></a>
**The end of a timed attempt** (#145). Moodle ends an attempt at the first call that *looks* at it after its time: a page, the summary, a save, even
one call of the quiz's card. It is submitted without the answers still on their way, or its grace period begins without them, or, in a quiz that
doesn't count late attempts, it is lost. Nothing else the API reads does that (measured: the poller's checks, deadlines, the course page, grades,
announcements, the quiz's settings and list of attempts). Its hand-in alone (`mod_quiz_process_attempt`) doesn't look first, and takes the last answers for a
minute after the end (`graceperiodmin`). So:
- **Only the hand-in goes out** from 8 seconds before the end (`QuizRules.EndingMargin`) until the attempt is handed in or Moodle's own task has closed
  it (5 minutes at most). Everything else answers 409 **`campus-virtual-quiz-hand-in`** (`endsAt`, `filesKept`) and sends nothing. The moment is
  checked again when the call has its turn. Before refusing, the student's list of attempts is read again, which ends none: the teacher may
  have given more time. The same holds for the end of a grace period, where the hand-in is the student's Submit.
- **What a client does with it:** keep the answers, wait for `endsAt`, then `finish` with `timeUp: true` and every answer not known to be saved; also
  with none. The quiz's card says it too (`attempts[].handIn`, `endsAt`) and stays readable.
- **`attemptEnds: true`** on the card, always, says that this API does all this. One without the field (v0.6.0) doesn't: a client then leaves the attempt
  to Campus Virtual.
- **The hand-in reads nothing first:** the answers are built from what the API last read of each question. Left out: a question answered later elsewhere,
  closed, not on a sequential quiz's page, or not read since the API started. When Moodle refuses them all because one was submitted elsewhere
  (it doesn't say which), it is sent again without each in turn, then without those read longest ago, and at last with none.
- **Files** that arrive in that time (nginx holds an upload until it has all of it) are kept in their draft area, `filesKept: true`, and go in with
  the hand-in. A client can wait a few seconds for a running upload before it hands in, and sends the slots back in `filesKept`, so that they are
  named in `leftOut` even if the API restarted.
  They stop waiting when the attempt goes on after all (a teacher gave more time) or other files of that essay are saved (#256): the student goes on from
  what Campus Virtual has, so a client says that those files aren't in.
- **`leftOut` goes by answer, not by question** (#256): when another device handed in first, an answer given after the one that is in is named. One given earlier
  isn't: the student replaced it themselves. Nor is one named because its reply was lost: the API saw it saved, or the finished attempt's review shows it.
  Where nothing tells (no `typedAt`, no review yet, an essay with a picture, a later answer given on Campus Virtual's website), it is.
- **A save near the end** isn't read back when that would come within 5 seconds of it: 502 `campus-virtual-written`.
- **The answer given last counts**, when the client says when it was given (`typedAt`, on the `serverTime` clock): against the time the other one was given,
  if the API saved that, else against Moodle's time for it. A save that got no reply is recognised as the API's own. A time still to come
  counts as now, one from before the attempt as none. Without `typedAt`, `savedAt` and `sequenceCheck` decide as before.
- **A quiz that ends at its closing time** (#277): Campus Virtual says a quiz's rules (`overduehandling`, `graceperiod`, `navmethod`) only while a student has access: with a
  grace period until that is over, else until the closing. Any student's read before that is kept in memory for the quiz (they are the same for everyone), so `rules` stay known
  for the hand-in after it. Not known after a restart of the API, or when nobody looked before: then they are null, as Campus Virtual has them.
- **What the API can't see:** an answer changed on Campus Virtual's website since it last read the question. An autosave there doesn't change the
  sequence check, so the hand-in replaces it.

**The quiz password**: Moodle checks it on every call of an attempt (start, pages, saves, finish), so the API keeps it once
Moodle accepted it, in `campus_virtual_quiz_passwords` (under the connection: disconnecting drops it): AES-256-GCM under a
key derived from the Campus Virtual key file for this purpose alone, the account and attempt as associated data. It goes
when the attempt ends (finish, seen finished or abandoned), when Moodle stops taking it (`password-needed` asks for it
again: `POST …/attempts` with it continues the attempt), and at the attempt's end plus its grace and an hour (14 days after it
was last given, for an attempt nothing ends).

**Questionnaires** (`CampusVirtualQuestionnaires`, #103; UPT's most used plugin after assignments and quizzes). The
plugin has no read web service: like the official app, the API reads its mobile screens through `tool_mobile_get_content`
(`mod_questionnaire`, `mobile_view_activity`) and turns their app templates into typed pages (`Questionnaires.cs`, written
against the plugin's own templates, which are the same in UPT's 5.0.3 and in 5.3; a page it can't read is 409
`campus-virtual-questionnaire-unsupported`: answer on Campus Virtual):

| Method + path | Answer |
|---|---|
| `GET /me/campus-virtual/questionnaires/{cmid}` | name, intro, `canAnswer` and Moodle's `notice` when not (closed, not open yet, answered already, not for this student), `latest` (the student's most recent response, or null: `id` (can be null), `status` `begun`, `sent` or `unknown`, `at`; see below), `inProgress` (true exactly when `latest` is `begun`: answering continues it while `canAnswer`), `submissions` (the responses known to be sent: `id`, Moodle's `submitted` text and `submittedAt`; listed only when the questionnaire lets students read their own back), `cvUrl` |
| `GET …/questionnaires/{cmid}/pages/{page}` | page `page` (from 1): `hasPrevious`, `hasNext` (on the last page the response is submitted), `notice`, `questions`, `end` (nothing left to answer: an answer skipped the last pages; submit from this page with no answers). A question: `id` (null for a label), `number`, `kind` (`label`, `yesNo`, `oneChoice`, `severalChoices`, `dropdown`, `rate`, `text`, `essay`, `number`, `date`, `slider`), `html` (sanitised, images through the file proxy), `required`, `options` (`value`, `html`, `other`: the "other" option, which takes a text), `rows` and `columns` of a rating (a column's `value` is a number, `-1` for `notApplicable`, or a named degree's own label; an Osgood scale's rows have `leftLabel`/`rightLabel`), `slider` (`min`, `max`, `step`, labels), `answer` saved so far, `answerHasFormatting` (an essay begun on Campus Virtual with more than paragraphs and line breaks: changing it saves it without them, so say so). **404** for a page it doesn't have, **409** `campus-virtual-not-allowed` with Moodle's notice when it can't be answered now |
| `POST …/questionnaires/{cmid}/pages/{page}` | `{ answers, move: "next" \| "previous" }`: saves the page (its answers become exactly these: Moodle drops the saved answer of a question left out) and moves; answers the page Moodle moved to. An answer: `{ questionId, value }` (yes/no `"1"`/`"0"`, an option's `value`, a text, an essay as plain text (`answer.value` is plain text already: show and send it as it is; sent back as it was read, it stays as Campus Virtual has it, formatting included), a number, a date `YYYY-MM-DD`, a slider), `{ questionId, values }` (several options), `{ questionId, rows: { rowId: columnValue } }` (a rating), and `other` (the "other" option's text). Moving on needs every `required` question answered (**400** `required` per question); going back doesn't. **409** past the first or last page |
| `POST …/questionnaires/{cmid}/submit` | `{ page, answers, confirm: true }` from the last page: saves it and submits; can't be undone (clients confirm twice; without `confirm` **400**). Answers the questionnaire read again (the new submission listed). **502** `campus-virtual-written` with `differs` (question ids): it was sent, and Campus Virtual shows other answers than those for these questions |
| `GET …/questionnaires/{cmid}/submissions/{id}` | a submitted response read back: every question with its answer. **404** for an id the student's start page doesn't list |

What is checked before a write and how it goes:
- **A fresh read of the page first**: the page must exist (Moodle renders a page past the last one with no questions and a
  submit button: 404, nothing sent), moving and submitting must be possible from it, and every answer must fit its
  question (an option it has, a text for a chosen "other", a number, a real date, a slider value on its range and step, a
  row and column of its rating; **400** `campus-virtual-invalid-input` with each problem's `questionId`).
- **Ids come from Moodle, never from a client**: the response id of that fresh read, and on submitting the questionnaire
  and survey ids of its own submit button. **No user id is ever sent**: UPT's 5.0.3 handler takes the user from it, and
  doesn't check that a response id or a submitted response's id is the student's own; `MobileContent` pins every call.
- **Values as Moodle reads them** (measured on the lab with UPT's version): a decimal comma becomes a point ("6,5" isn't
  numeric to PHP, so the answer would be dropped and the page refused as missing it); an essay goes as HTML paragraphs (the
  website's editor writes HTML), or as Moodle stores it when it comes back as it was read (#169); a line of text (an "other" option's too) goes escaped and is read as plain text, since
  Moodle cleans and stores it as HTML (`I like <this>` lost its last word, `R&D` read back as `R&amp;D`, #198); a named degree as its label (Moodle maps it back).
- **What is sent is all there is** (#198). The plugin's app function, the only one we can call, adds the last page's answers to
  those the page had saved (after going back a page, or a "Save" on the website); its website replaces them. Moodle's own app has
  this fault. So the page's saved answers are taken out first (a move back with no answers, the one call that replaces), the page is
  read again to be sure they are gone, and only then is it submitted. If Campus Virtual refuses the submission, the answers are saved
  on the page again. After it, the response is read back where the questionnaire lets students read theirs, and compared with what
  was sent. Saves and submissions of one questionnaire wait for each other.
  **For the clients:** between the clearing and the submission the last page is empty on Campus Virtual. It goes on when the client goes
  away, but the API can be stopped or Campus Virtual fail in between. So keep what the student typed until the questionnaire is known to
  be sent. After `mayBeWritten` or a dropped connection, load the questionnaire and compare `latest` with the one from before:
  `sent` and different, it was sent; `begun`, or the same as before, it **wasn't**, and the answers in the app are the only copy of that
  page (offer to send them again, or, with `canAnswer` false, say that they weren't sent before it closed); `unknown`, say that Campus
  Virtual doesn't tell and link to it.
- **An answer can skip the last pages** (#200): the website then ends the questionnaire; the plugin's app function shows the last page
  anyway, with its required questions, and says nowhere that it was skipped. So after a move onto the last page the API asks: a move
  back from one past it goes to the last page that applies. When that is an earlier one, the client gets **the end** instead:
  `end: true`, no `questions`, `hasNext` false and the `page` to submit from (with no answers) or to go back from. Asking empties the
  last page, so what was saved on it is put back when it applies, and it is asked again before submitting from the end.
- **"Sent" is said only when it's known** (#201). Campus Virtual lists a begun response among the sent ones, and the button that tells
  them apart isn't there once the questionnaire has closed, or when students can't read their own responses. While it can be
  answered, its first page says which response it goes on with. When it can't, `latest` is what the API last saw or did
  (`campus_virtual_questionnaire_responses`): `begun` if it wasn't saved again since, `sent` if we saw or sent it so (or when Moodle's
  notice says that it was answered already), and else `unknown`. **`inProgress` false is no proof that something was sent**, nor is a
  feedback's: there, `submitted` is.
- **What the page doesn't show, Moodle checks** (a text's maximum length, a number's digits, a checkbox maximum, a
  rating's "each column once"): it answers the same page with its notice and saves nothing, and the API answers **422**
  `campus-virtual-write-refused` with that notice in `reasons`.
- **Calls**: a page is one call, a save two (the fresh read, the write), a submission up to six (also the clearing and its check, the start page and the read-back), plus `core_course_get_course_module`
  each time; the questionnaire one more while a response is in progress (its first page names the response's id, which
  Moodle also lists among the submitted ones). The reads log nothing on Campus Virtual but the web service call itself (no
  view, no completion); submitting logs `attempt_submitted` and completes the activity, as on the website.

**Attendance** (`CampusVirtualAttendance`, #103). The plugin's web service functions aren't in the mobile service, so like
the official app the API uses its mobile screens (`AttendanceViews.cs`), which set what can be done (measured on the lab
with UPT's plugin version):

| Method + path | Answer |
|---|---|
| `GET /me/campus-virtual/attendance/{cmid}` | name, the student's attendance `grade` (the gradebook's numbers; null when the course doesn't grade it or shows no grades), `cvUrl`. **Nothing on Campus Virtual is opened** (see below) |
| `POST …/attendance/{cmid}/sessions` | `{ "confirm": true }`: opens the attendance as the official app does. `sessions` from a few hours ago to a day ahead (Moodle's window, 6 h back and 24 h ahead by default): `time` (Moodle's text) and `startsAt`/`endsAt` when it can be read, `group`, the student's `status`, and for a session they may mark now its `id` and `marking` (`statuses` to choose from, `passwordRequired`, `someHiddenByTime`, `notices`). `summary`: sessions taken, the points and percentage they earned, all sessions and their percentage, the most points and percentage still possible. `notices` (`passwordWrong`, `statusUnavailable`, `noStatus`, `sharedAddress`, `network`, `closed`, `unexplained`). `recordedWhileOpening`: opening made Campus Virtual record a status on its own (below) |
| `POST …/attendance/{cmid}/sessions/{sessionId}` | `{ "statusId": 9, "password": "…", "confirm": true }`: marks the student in that session, when a fresh open offers it (else **409** `campus-virtual-not-allowed`) with one of its form's statuses (**400** `option`) and its password when it asks for one (**400** `password`; ignored when it doesn't). Moodle's answer must show the session marked, else **422** `campus-virtual-write-refused` (a wrong password: the plugin often loses the reason, so it says so). Answers the attendance as Moodle shows it after |

What the plugin's mobile screens set:
- **Opening the attendance is a write.** For a session in progress that the teacher set to assign a status on opening (no
  password), Moodle records it as soon as the view is read, updates the grade, and then fails the call (the plugin's event
  lacks the session id). So the API opens it only on the student's request with `confirm`, reads it again after that
  failure, and says so (`recordedWhileOpening`). `GET` never opens it.
- **No history**: only the sessions in Moodle's window, without their descriptions, and an id only for a session that can
  be marked now. The summary is the plugin's own (its "points of all sessions" row repeats the percentage: left out).
- **Marks come from CampusPulse's server's address.** Moodle records the caller's address with each mark (`ipaddress`): for
  marks through the API, the server's, for every student. A session limited to the campus network can't be marked from
  here, and one that refuses a second student from the same address takes only the first CampusPulse student's mark;
  Moodle refuses both itself (the session shows no way to mark, or the mark isn't recorded). The plugin's template loses
  the name of those two messages (it keys them by number): `unexplained`.
- **Calls**: the activity two (the course module, the grade report); opening one or two, plus one per session to mark (its
  form); a mark three or four.

**Feedback activities** (`CampusVirtualFeedbacks`, #103; Moodle's own survey, mod_feedback), through its web service
functions (`FeedbackActivities.cs`; an item type it doesn't know, such as a captcha, is 409
`campus-virtual-feedback-unsupported`: answer on Campus Virtual):

| Method + path | Answer |
|---|---|
| `GET /me/campus-virtual/feedbacks/{cmid}` | name, intro, `anonymous`, `multipleSubmit`, `opensAt`/`closesAt`, `canAnswer` and `reason` when not (`notOpen`, `closed`, `submitted`, `notAllowed`), `submitted` and `submittedAt` (not for an anonymous one), `inProgress` (answers saved on its pages: answering continues them), `cvUrl` |
| `GET …/feedbacks/{cmid}/pages/{page}` | page `page` (from 1): `hasPrevious`, `hasNext`, `items`. An item: `id`, `number` (when the activity numbers its items), `kind` (`label`, `info`, `oneChoice`, `severalChoices`, `dropdown`, `rated`, `number`, `text`, `textArea`), `text` (the question), `html` (a label's content, sanitised), `required`, `horizontal`, `options` (`value`: its number, what an answer sends; `label`), `min`/`max` of a number, `maxLength` of a text (characters), `answer` saved so far (an `info` item's is the value Moodle fills in itself: the course, the time). **404** for a page it doesn't have, **409** `campus-virtual-not-allowed` when it can't be answered now |
| `POST …/feedbacks/{cmid}/pages/{page}` | `{ answers, move: "next" \| "previous" }`: saves the page (its answers become exactly these) and moves; answers the page Moodle moved to. An answer: `{ itemId, value }` (an option's `value`, a number, a text) or `{ itemId, values }` (several options). Moving on needs every `required` item answered (**400** `required` per `questionId`); going back doesn't. **409** from the first page back, or on from the last one (submit it) |
| `POST …/feedbacks/{cmid}/submit` | `{ page, answers, confirm: true }` from the last page: saves it and submits; can't be undone (clients confirm twice; without `confirm` **400**). Answers `feedback` read again and `messageHtml` (the page Moodle shows after submitting) |

What Moodle's functions set (measured on the lab):
- **Moodle refuses a page without a word** (no page to go to, nothing saved) when a required item is missing, a number is
  outside its range or a text over its length, so each is checked first (**400** with the item's `questionId`); a page
  Moodle still doesn't take is **422** `campus-virtual-write-refused`.
- **Items that depend on an earlier answer** appear on a page once that answer is saved (Moodle leaves the others out).
  Moodle moves on only to a later page with items, and **submits when there is none**: so the API reads the pages ahead
  before every save, and a page with nothing to show after it is the last one (moving on from it is refused; submitting it
  needs `confirm`).
- **Values as Moodle takes them**: an option by its number, several as `multichoice_<id>[n] = n` (one field "1|3" stores
  nothing), a decimal comma as a point, texts trimmed and counted in characters as Moodle does.
- **No read-back**: once submitted, Moodle gives the student no items at all (neither the pages nor the item list), so
  submitted answers can't be shown, as on the website.
- **Calls**: the activity four or five (the course module, the activities of its course, access, saved answers, the time
  submitted); a page five or six (the module, the activities, access, the page, saved answers, the next page while one
  follows); a save up to ten (that fresh read, the write, the page moved to); submitting nine. The reads log nothing but
  the web service call; submitting completes the activity, as on the website.

**Databases** (`CampusVirtualDatabases`, #103; mod_data: entries students add, such as a project gallery), through its
web service functions (`DatabaseActivities.cs`):

| Method + path | Answer |
|---|---|
| `GET /me/campus-virtual/databases/{cmid}` | name, intro, `fields` (`id`, `kind`: `text`, `textArea`, `number`, `date`, `menu`, `radioButtons`, `checkboxes`, `multiMenu`, `url`, `file`, `picture`, `latLong`, `other`; `name`, `description`, `required`, `options`, `canFill`: CampusPulse can send it), `canAdd` and `reason` when not (`notOpen`, `closed`, `notAllowed`: no right or the most entries reached, `needsCampusVirtual`: a required field CampusPulse can't fill), `needsApproval`, `myEntries`, `maxEntries`, `entriesToAdd`, `entriesBeforeViewing`, `opensAt`/`closesAt`, `cvUrl` |
| `GET …/databases/{cmid}/entries?page=` | 20 a page (from 1), as Moodle lists them, and `total`: an entry's `author`, `mine`, `createdAt`, `modifiedAt`, `awaitingApproval`, `values` in the fields' order (`text`; `html` for a text area, sanitised; `values` for checkboxes and multi-selects; `date`; `files` through the file proxy, a picture without its thumbnail and with its alternative text in `text`) |
| `POST …/databases/{cmid}/entries` | `{ values: [{ fieldId, value }], confirm: true }` (`values: [...]` for checkboxes and multi-selects; a date `YYYY-MM-DD`; a text area as plain text): adds the student's entry when a fresh read says they may; answers the entry read again. **400** per `fieldId` (a field it can't take or given twice, an option it doesn't have, a number, date or web address that isn't one, a required field missing, nothing filled in), **409** `campus-virtual-not-allowed` with `reason`, **422** `campus-virtual-write-refused` with Moodle's notifications ("Title: …") |

What Moodle's functions set (measured on the lab):
- **Files, pictures and locations aren't sent**: an entry needing one is added on Campus Virtual (`needsCampusVirtual`);
  optional ones stay empty.
- **Values as Moodle takes them**: each JSON-encoded (a string, an array for checkboxes and multi-selects), a date as its
  `day`, `month` and `year`, a text area as HTML paragraphs with its format and no draft files; a decimal comma as a point;
  a web address only absolute `http`/`https`. Moodle stores a date as that day at midnight UTC.
- **No `groupid` is sent**: Moodle puts the entry in the student's group itself. CampusPulse doesn't change or delete
  entries (Campus Virtual does), so adding one is confirmed twice (`confirm`).
- **Calls**: the database four (the course module, the databases of its course, access, fields); a page of entries four;
  adding six (with the fresh read and the entry read again). Viewing logs nothing but the web service call.

**Messages and people** (`CampusVirtualChat`; Campus Virtual's own messaging, UX spec 08). The shapes name no Moodle
concept (`ChatConversation`, `ChatMessage`, `ChatPerson`, text ids, `channel: campusVirtual`), so a CampusPulse chat can sit
beside it later as a channel of its own, never mixed in one thread.

| Endpoint | Answers |
|---|---|
| `GET /me/campus-virtual/conversations?filter=&kind=&page=` | 50 a page, the latest activity first (`filter` `unread` within the page, `starred`; `kind` `private`, `group`, `self`): title, the other members (`staffIn`: the student's courses where they teach), the last message, `unread`, `starred`, `muted`, `canSend`; `unread` counts by kind, with the starred ones only in `starred` (all together: the badge) |
| `GET …/conversations/{id}?page=` | the conversation and 20 messages, oldest first (`page` 1 = the 20 before): `text` (as typed: one line break per break), sanitised `html`, `own`, time |
| `POST …/conversations` | `{ userId, text }`: the first message to a person (makes the private conversation) |
| `POST …/conversations/{id}/messages` | `{ text }`: sends; plain text, at most 4096 bytes of UTF-8 (Moodle's limit: `empty`, `tooLong`). **No confirmation dialog** in the clients: the Send button names the recipient (Sebastian's decision) |
| `POST …/conversations/{id}/read` | **204**: marks it read on Campus Virtual; clients call it when they open the conversation (Sebastian's decision: opening marks read) |
| `PUT`/`DELETE …/conversations/{id}/star`, `…/mute` | star, mute (the student's own list) |
| `DELETE …/conversations/{id}` | **204**: deletes it for the student only (the others keep theirs) |
| `GET /me/campus-virtual/people?q=` | people who share a course with the student (Moodle's search; site-wide messaging is off at UPT), teaching staff first, with their messaging state (`canMessage`, `requiresContact`, contact, blocked, requests) |
| `GET …/people/{userId}` | a card: messaging state, the courses shared (their roles there), the private conversation, and **`email` where one can be found** (`emailSource`): their Campus Virtual profile when its owner shows it to course participants, else their department's staff page (`staffPage`, below), else a shared course's own text naming them (an address on their line); Moodle hides most at UPT. `staffPages`, for teaching staff only: the page the address came from, or with none found, the departments' pages to look them up on |
| `PUT`/`DELETE …/people/{userId}/block` | block, unblock. **409** `campus-virtual-cannot-block-staff` for teaching staff (Moodle lets them message anyone, `canmessageevenifblocked`, and answers a block as done while changing nothing): nothing is sent; a block Moodle didn't make is refused the same way |
| `GET …/contacts`, `GET …/contact-requests` | contacts; requests the student received |
| `POST …/contact-requests` `{ userId }`, `POST …/contact-requests/{userId}/accept`, `…/decline` | ask (not a contact, none pending, Moodle lets the student); answer a request the student received |

Every messaging function acts as the token's own user only: the parameter that names that user (`userid`,
`currentuserid`, `referenceuserid`, or `requesteduserid` to answer a request) is checked against the connection's Moodle
account at the call (`MoodleFunctions.ActingUser`).

**Teachers' addresses from the staff pages** (`StaffDirectory.cs`; Sebastian's decision, 2026-12-07: store them, the
departments publish them and teachers give them out anyway). A background service reads the AC faculty's two public
staff pages, `cs.upt.ro/people/academic-staff` (paged; addresses written `first.last (at) cs.upt.ro`) and
`www.aut.upt.ro/cadre_titulare.php` (`mailto:` links), into `staff_directory`. Their robots.txt allows both pages.
- **When:** wherever Campus Virtual is configured (a key file), at start and then hourly it checks each site, and reads one again once its rows are a week old
  (`CampusVirtual__StaffDirectory__RefreshDays`). Pages are read one at a time, 5 s apart (`PageDelaySeconds`); a
  refresh is 6 requests, as `CampusPulse/1.0 (staff directory; +https://github.com/CampusPulse-ro/api)`.
- **A bad read changes nothing:** a page that fails, or a site that yields under 10 people (`MinEntries`) or under half
  of what is stored, keeps the stored rows. Otherwise the site's rows are replaced in one transaction.
- **Kept:** the name as written, a match key, the address (only `@…upt.ro`; a private address on the page is skipped),
  the teacher's profile page (cs) or the list (aut), when it was read. Logs say counts only.
- **Matching:** only for teaching staff of the student's courses (a course contact, or a teacher in a course they
  share), never classmates. The key is the name's words without
  diacritics (ș/ş, ț/ţ alike), titles, ranks, initials or case, in alphabetical order, so "Prof.dr.ing. Daniel CURIAC"
  and Campus Virtual's "Daniel Curiac" match, and "Ana-Maria Popescu" is "Ana Maria POPESCU". The card shows the address
  only when the key matches entries with **one** address; with none or several, `staffPages` links the departments'
  pages instead.
- **Privacy notice** (the clients' privacy page carries this line): *"Teachers' work email addresses shown in
  CampusPulse come from the public staff pages of UPT's Computer and Information Technology and Automation and Applied
  Informatics departments (cs.upt.ro, aut.upt.ro), refreshed weekly. An address is shown only when a teacher's name
  matches exactly one entry. To have an address corrected or removed, write to campuspulse@thorsp.net."*
- On the Pi the two hosts are in the egress allow-list (`deploy/pi/egress-allow`); installing it is the manual step in
  `deploy/pi/README.md`.

**Notifications** (CampusPulse's own inbox, UX spec 09; `Notifications.cs`, `CampusVirtualPolling.cs`). A background
service polls each connected student's Campus Virtual and turns what is new into inbox items, pushed to their phones
through the Expo setup above (the devices of `POST /me/devices`):

| Endpoint | Answers |
|---|---|
| `GET /me/notifications?before=` | `{ items, unread, more }`: 50 a page, newest first (`before` = the last item's `id` for the next page). An item: `id`, `kind` (`message`, `grade`, `announcement`, `campusVirtual`, `quizOpens`, `signupOpens`), `courseId`, `title`, `body`, `target` (what it opens: `conversation:<id>`, `grades:<courseId>`, `discussion:<id>`, `quiz:<cmid>` and `choice:<cmid>` (the activity's panel), `connect` (the screen to connect Campus Virtual), `group` (the one to pick the study group), `subjects` (the current or coming semester's subjects step), or a Campus Virtual address for `campusVirtual`), `createdAt`, `read` |
| `POST /me/notifications/read` | `{ "ids": [ … ] }` (1 to 500 of the student's own; others' are ignored) or `{ "all": true }` → **204**; **400** for neither |
| `GET`/`PUT /me/notification-settings` | `{ messages, grades, announcements, campusVirtual, reminders }`, all `true` until changed: which kinds are **pushed**; the inbox keeps every kind. `reminders`: the watched openings (`quizOpens`, `signupOpens`); a `PUT` without it leaves it as it was |
| `GET /me/campus-virtual/unread` | `{ messages, notifications, polledAt }`: Campus Virtual's own count of unread conversations (`core_message_get_unread_conversation_counts`: the conversation list's `unread` counts, private + group + self + starred) at the last poll, and at once after `POST …/conversations/{id}/read`; unread inbox items. No call to Campus Virtual |

What it finds, each once (a unique source key per student):
- **message**: a conversation whose last message, from someone else, came after the last poll and is unread, not
  muted. Title: the sender (and the group's name); the push's body is the message's text (≤ 180 characters), which is
  **never stored**: the item keeps who and where only. Pushed with high priority. The check asks for the unread counts and,
  only when something is unread, for the conversations (#228): Moodle counts both with the same conditions, so with nothing
  unread there is nothing to tell.
- **announcement**: a news-forum discussion posted since the last poll (the announcements feed, which never reads the
  posts, so nothing is marked read). Title: the course; body: the subject; the push adds the author and an excerpt.
- **grade**: a grade item that got a grade or a new one since the poller last read that course's grade report (the same
  snapshot as "new since your last visit"). Body: `<item>: 9.25 / 10`.
- **campusVirtual**: Campus Virtual's own notifications (`message_popup_get_popup_notifications`), newer than the last
  seen, **in our words** (#195, `CampusVirtualNotices`): title, the course; body, a line written from the notification's data. A quiz opens, its time ran out, or it was handed in; an assignment is due, was due,
  is due in a week, or was handed in by someone else; a new discussion or reply. Any other kind is told as Campus Virtual wrote it,
  without a second line that repeats the first. Left out: the receipt of the student's own hand-in, also the one for their group.
- **One event, one item.** A later notice takes the place of the earlier one, **which leaves the inbox** (its push is replaced on the
  phone): our "opens in 10 min" that of Campus Virtual's from the days before (and Campus Virtual's isn't added after ours),
  "was due" that of "is due", a moved date that of the old one. A notification about an announcement is told as the announcement, also
  when it is read first. A grading one (`feedbackavailable`, quiz graded) brings the grades check forward, and the grade is told;
  when there is none to tell (comments only), a **grade** item says "New feedback on …" and opens the activity.
- **quizOpens**, **signupOpens**: the openings the student watches ([watches](#watches)), at their minute, pushed with high
  priority and never after they stop being true (the opening, the closing), whatever
  the polls above; and, in the inbox only, the quizzes of their courses about to open that they didn't watch.
- **campusVirtual** with `target` `connect`: **the access to Campus Virtual ended**, once for each end, 10 minutes after Campus
  Virtual refused it (so not to a student who connects again by then), or at 8:00 when that is at night (from 22:00), pushed while the student keeps any kind on (#181). It isn't
  announced beforehand: until a token ends, Moodle hands out the same one, so connecting again earlier changes nothing. The date
  is `expiresAt` in `GET /me/campus-virtual` (the latest it can end): the apps show it in the settings.
- **campusVirtual** for an assignment due soon: Campus Virtual's own notice, two days before. It sends none for an assignment with only a cut-off date,
  nor for one that counts as done without a hand-in, so the poller tells those itself (#255): within the last two days, between 8:00 and 22:00, once for each date, while
  not handed in. It comes with the counts (every 6 hours): one more call for the student's assignments when something isn't handed in, and the timeline
  only when one with a due date is left.
- Nothing from before the student connected: the first poll of each kind is the baseline (but an assignment still to come is told).
- Grades and counts cover the student's current courses (not ended) that the courses list has kept a row for: the
  poller makes no course rows of its own (and upserts its state row), so it never races the student's own requests. A
  list that adds courses brings both checks forward to the next tick.
- **Nothing a teacher can see** (#112): the poller and the watches use a *background* session (`MoodleSession.Background`),
  for which `MoodleClient` refuses every write and every read with a side effect (`MoodleFunctions.SideEffectReads`,
  measured on the lab by diffing Moodle's log around each call): `mod_assign_get_submission_status` logs "feedback viewed"
  for the student whenever it shows them feedback (a graded attempt, or comments without a grade), so the hand-in counts
  come from the course's **activity overview** (`core_courseformat_get_overview_information`, `modname=assign`: one read a
  course, logging nothing), whose statuses are Moodle's labels in the student's language: "Trimis pentru notare" (under
  "Status răspuns") or "Submitted for grading" (under "Submission status"). A course in another language keeps its last
  count. `mod_forum_get_discussion_posts` (marks posts read) and `tool_mobile_get_content` (the attendance view can record a
  status) are on that list too. Every other read logs only the web service call itself, as any client's does.

**Rates** (`CampusVirtual__Poller__*`, UX spec 09 §9.5): the student is **active** after any Campus Virtual request,
the inbox or the badges in the last 15 minutes (`active_at`, the database's clock, written at most once a minute).

| Check | Active | Idle |
|---|---|---|
| Messages | 60 s | 10 min |
| Campus Virtual's notifications | 2 min | 15 min |
| Announcements | 15 min | 1 h |
| Grades | 1 h, and right after a grading notification | 3 h, idem |
| Counts (handed in, attempted) | 6 h, and at the next tick after a save through the API | 6 h |
| Upcoming quizzes (followed for "opens soon", [watches](#watches)) | 6 h | 6 h |

A tick every 15 s (`TickSeconds`) takes at most 30 students with checks due (`MaxStudentsPerTick`), the latest first for how
often they should be polled, and polls 4 of them at once (`StudentsAtOnce`); their calls go after the students' own requests
([limits](#campus-virtual-limits-and-timeouts)). A model of this with 500 connected students, a tenth of them using the app,
at 0.3 s a call: messages every 1.5 min for those (35 min when students were polled one at a time), 14 min for the others,
5.5 calls a second of the 8. A counts check costs one call per course. A refused token marks the connection `reconnect` and
stops polling it. `CampusVirtual__Poller__Enabled=false` turns it off (the tests do). Items are kept **90 days**.
Tables: `notifications`, `notification_settings`, `campus_virtual_poll_states`, `campus_virtual_watches`, all deleted
with the account. Logs:
`Notifications for <account id>: <n> new, <n> pushed, <n> refused`; a poll that stops on a Campus Virtual error says
which (EventId 871).

**The global cap:** every student's calls to Campus Virtual together go at most `CampusVirtual__MaxCallsPerSecond` (8) a
second, and past it they take turns: see [Limits and timeouts](#campus-virtual-limits-and-timeouts).

**What the server keeps of courses** (`campus_virtual_courses`, `campus_virtual_files`): per student and course, the names,
when it was listed and when access ended, the last visit, the re-tags, and **snapshots** of the structure (the contents
as built, with when each item was first seen and changed) and of the grades. They feed "new since your last visit",
search and **history**: kept while access lasts, frozen when Campus Virtual stops answering (the last good copy, never
overwritten by the empty answer), until the student deletes them. And when each forum discussion was last opened
(`campus_virtual_discussion_reads`), the poller's state and the inbox (below). Never file bytes, message texts or post
bodies.

**Writes are checked before they are sent** (shared `CLAUDE.md` → Campus Virtual): only from an explicit request of the
student, which the clients put behind a confirmation naming what changes.
- A fresh read must say Moodle allows it: editing (`canedit`, open, before the cut-off or the student's extension, not
  locked), submitting (`cansubmit`, a draft, drafts on), manual completion, a new discussion (`can_add_discussion`), a
  reply, edit or deletion (the post's own capabilities), a choice answer (open, not full, changeable), a comment
  (`canpost`). Otherwise **409** `campus-virtual-not-allowed` (`reason` when known), and nothing is sent.
- The input must fit the activity's rules, which Moodle's web service doesn't all check (measured on Moodle 5.2: it
  enforces the word limit but stores a .txt in a PDF-only assignment): the word limit (counted as Moodle counts), the
  files' count, size and types, the statement (needed to save an assignment without drafts, and to submit), not a text
  with images pasted on the website (a save from here would drop them). Otherwise **400** `campus-virtual-invalid-input`
  with every problem in `inputProblems` (`kind`: `empty`, `tooManyWords`, `typesUnknown`, `tooMany`, `tooBig`,
  `wrongType`, `statement`, `embeddedFiles`, `sizeMismatch`, `subject`, `noAttachments`, `group`, `option`, `tooLong`, and
  the fields each has), and nothing is written.
- **Files** are streamed through to the student's private draft area on Campus Virtual (`/webservice/upload.php`), each with
  exactly its declared size (else `sizeMismatch`), and become the submission only with the save after them. Their names go
  as raw UTF-8 in `filename="…"`, as browsers send them (Moodle stores an RFC 2047-encoded name literally). A save with
  files replaces the whole set, so the files to **keep** (`keep`) are copied first: downloaded from Campus Virtual and
  uploaded into the new draft area, then the new ones; kept and new are checked together (count, size, types, no two of the
  same name: `duplicate`; a `keep` id that isn't the submission's: `unknownFile`). A files-only save on an assignment with
  an online text sends the stored text back unchanged (Moodle refuses one without it). A submission or forum post may be
  up to `CampusVirtual__MaxSubmissionBytes` and 5 minutes.
- **Once a submission save or a forum post has reached the API it is finished**, whatever the client does (a phone freezes
  a backgrounded app mid-request): nginx has the whole body before passing it on and keeps the connection when the client
  goes (`proxy_ignore_client_abort`), and the API reads the body, uploads, writes and reads again on its own timeout
  (`CampusVirtual__UploadTimeoutSeconds`), not the request's cancellation. The result is what the next read shows. Each
  is logged once: `Campus Virtual submission save|forum post for <account id>: <outcome>; client connected|gone` (outcome:
  `done`, `refused <problem type>`, `not made: <reason>`, `timed out`, `failed`; never what was sent).
- Moodle's answer is checked: `exception`, `status: false` and any warning mean it didn't happen: **422**
  `campus-virtual-write-refused` with its `reasons` (plain text). The data is read again and returned.

**When it can't be used:** **409** `campus-virtual-not-connected` when there is no connection (never made, or the student
disconnected it or unlinked UPT): offer "Connect". **409** `campus-virtual-reconnect` when Campus Virtual refused the token
(`invalidtoken`), on this call or before: the token is dropped and the refusal kept until the student connects again; offer
"Your access expired, connect again". Moodle's `accessexception` is its answer to a token that just expired, but also when
the web service is off or lacks a function, so the API asks who the token is once more before it drops anything: a change of
the site's settings answers 502 (below) and costs nobody their connection. Either way: run the launch
flow and `PUT` again. **502** `campus-virtual-unavailable` (no answer, or
not Moodle's), **502** `campus-virtual-error` (Moodle answered with an error: its code in `moodleError`, its message as the
detail). **503** `campus-virtual-not-configured` without a key.

**How the token is kept** (`campus_virtual_connections`, one row per account):
- AES-256-GCM with a random 96-bit nonce per encryption and **the account id as associated data**, so a row copied to
  another account doesn't decrypt there (the token is dropped instead, as a refused one). The 32-byte key comes from `CampusVirtual__KeyFile`
  (lines `<version>=<base64>`; the highest version encrypts, every listed one decrypts; rows move to the newest key as
  they are used) and is in no database, repository or backup: losing it only means every student connects again. On the
  Pi it is a systemd credential (deploy/pi/README.md, *Campus Virtual key*).
- Only the ciphertext, the nonce, the key version, the Moodle account (id, username, name) and times are stored. The
  token is decrypted only to call Campus Virtual, never returned and never logged.
- When Campus Virtual refuses the token (or it can't be decrypted any more: its key version left the key file), the
  ciphertext, nonce and key version are set to null and `refused_at` set: the row stays only to say `reconnect`. A check
  constraint keeps a row either a whole token or a refusal, never both and never a part of one.
- The whole row goes with the account (`ON DELETE CASCADE`), when UPT is unlinked (it was connected as that UPT account)
  and on `DELETE /me/campus-virtual`.

**Calls to Campus Virtual** go only through two allow-lists (`CampusVirtual/MoodleFunctions.cs`), checked at every call:
reads (`core_webservice_get_site_info`, `core_calendar_get_action_events_by_timesort`,
`core_completion_get_activities_completion_status`, `mod_assign_get_assignments`, `mod_assign_get_submission_status`,
`core_files_get_unused_draft_itemid`, `core_user_get_users_by_field` only as `field=id` with one id, the token's own, to
read its email and cohort code: any other lookup is refused before it goes out, `core_enrol_get_users_courses`,
`core_course_get_courses_by_field`, `core_course_get_contents`, `core_course_get_course_module`,
`core_message_get_member_info`, `gradereport_user_get_grade_items`, `gradereport_user_get_grades_table`,
`mod_page_get_pages_by_courses`, file fetches from `/webservice/pluginfile.php`, `mod_forum_get_forums_by_courses`,
`mod_forum_get_forum_access_information`, `mod_forum_can_add_discussion`, `mod_forum_get_forum_discussions`,
`mod_forum_get_discussion_posts`, `mod_forum_get_discussion_post`, `core_group_get_activity_allowed_groups` only with the
course module (the token's own user), `mod_choice_get_choices_by_courses`, `mod_choice_get_choice_options`,
`mod_choice_get_choice_results`, `mod_choicegroup_get_choicegroup_options` only with the token's own user id, and
`core_comment_get_comments` only for assignment submission comments, `core_message_get_conversations`, `_get_conversation`,
`_get_conversation_messages`, `_get_conversation_between_users`, `_get_unread_conversation_counts`, `_message_search_users`,
`_get_user_contacts`, `_get_contact_requests`, `core_user_get_course_user_profiles`, `mod_quiz_get_quizzes_by_courses`,
`_get_quiz_access_information`, `_get_quiz_required_qtypes`, `_get_user_attempts` and `_get_user_best_grade` (both only with
the token's own user), `_get_quiz_feedback_for_grade`, `_get_attempt_access_information`, `_get_attempt_review`,
`_get_attempt_data`, `_get_attempt_summary`, `core_courseformat_get_overview_information` (assignments' statuses for the
poller's counts), `mod_feedback_get_feedbacks_by_courses`,
`_get_feedback_access_information`, `_get_page_items`, `_get_unfinished_responses` and `_get_last_completed` (the token's own
user only: they take none), `mod_data_get_databases_by_courses`, `_get_data_access_information`, `_get_fields`,
`_get_entries`, `_get_entry`,
`message_popup_get_popup_notifications`
only for the token's own user (`useridto`)) and writes
(`core_completion_update_activity_completion_status_manually`, `mod_assign_save_submission`, `mod_assign_submit_for_grading`,
the draft upload, `mod_forum_add_discussion`, `mod_forum_add_discussion_post`, `mod_forum_update_discussion_post`,
`mod_forum_delete_post`, `mod_choice_submit_choice_response`, `mod_choice_delete_choice_responses`,
`mod_choicegroup_submit_choicegroup_response`, `mod_choicegroup_delete_choicegroup_responses`, `core_comment_add_comments`
only one submission comment at a time, `core_comment_delete_comments`, `core_message_send_instant_messages`,
`_send_messages_to_conversation`, `_mark_all_conversation_messages_as_read`, `_set_favourite_conversations`,
`_unset_favourite_conversations`, `_mute_conversations`, `_unmute_conversations`, `_delete_conversations_by_id`,
`_create_contact_request`, `_confirm_contact_request`, `_decline_contact_request`, `_block_user`, `_unblock_user`,
`mod_quiz_start_attempt`, `_save_attempt`, `_process_attempt`, each only with its ids, the quiz password as the only preflight
data and a question's own fields (never `:flagged`, never `forcenew`), `mod_quiz_view_attempt` only to move a sequential
attempt one page forward, `core_question_update_flag`, `mod_feedback_process_page` only with its activity, page, direction
and the items' own fields (never a course), and `mod_data_add_entry` only with its database and the fields' values (never a
group, only the parts of a field the API fills)). `tool_mobile_get_content` is on both lists and goes out only
as one of `MobileContent`'s pinned uses (an exact component and method, its arguments by name and shape, never a `userid`):
a questionnaire's start page, a page, a submitted response, an attendance session's self-marking form (reads); saving a
questionnaire page, submitting it, opening the attendance (it can record a status), marking a session (writes). Never
`tool_mobile_call_external_functions` (it would call anything), `tool_mobile_get_autologin_key`, anything that changes
the account, or any `*_view_*` function but `mod_quiz_view_attempt` (they record views and completion): those are refused
even if added to a list. The office-file converter comes in a later PR.

**What newer Moodle versions change for these calls.** Compared on 2026-12-23: the code of every core function on the two
lists in Moodle 5.2.3 (the test lab's) with 5.2.6 and 5.3.2, and the changes to what they rest on (the token's sign-in,
uploads, file fetches, messages, quiz attempts, the grade report). The next check starts from these versions.

| Function | Change | For students |
|---|---|---|
| `core_grades_get_gradeitems` | 5.1.9, 5.2.5 and 5.3.1 (MDL-89455): only with the right to see everybody's grades | no longer called: the grade headings' names come from `gradereport_user_get_grades_table` (#232) |
| `mod_quiz_get_quizzes_by_courses`, `core_calendar_get_action_events_by_timesort` | 5.3 (MDL-82521): a quiz can have a due date besides its closing time, with a calendar event of its own | such a quiz would be in Deadlines twice (#233) |
| `mod_assign_get_submission_status` | 5.3 (MDL-89346): with several markers, each one's feedback comes in `markerfeedback` too | not read: only the feedback given as the assignment's is shown |
| `gradereport_user_get_grade_items` | 5.3 (MDL-64304): a category's item has the category's name and its `parentcategoryid` | none; the names' own call could go |

The other core functions are the same, or differ only in fields the API doesn't read. The stricter checks of 5.2.5 in
forums, lessons, feedback and quizzes concern teachers' pages, or ids that don't belong together. **Not covered:** functions
of plugins (`mod_choicegroup_*`, the questionnaire and attendance screens of `tool_mobile_get_content`), which have versions of
their own.

**Usage log:** every call is one Information line, `Campus Virtual <function> for <account id>: <outcome> in <n> ms`
(outcomes: `ok`, `token-refused`, `error <moodle code>`, `refused`, `unreachable`, `timeout`, `http-<status>`,
`not-json`, `too-short`, `cancelled`), category `CampusPulse.Api.CampusVirtual.MoodleClient`. Never the token, the
parameters or Moodle's answer. All calls come from the Pi's one address, through the egress proxy (`cv.upt.ro:443` in
[`deploy/pi/egress-allow`](deploy/pi/egress-allow)).

**Campus Virtual's release** (#235): `Campus Virtual runs Moodle {Release}`, Information, once after each start, and
`Campus Virtual runs Moodle {Release} now, {Before} before: …`, a Warning, when it was updated since; category
`CampusPulse.Api.CampusVirtual.CampusVirtualRelease`. Read when a student connects and once a day by the poller, one call for all
students together. An update while the API restarts is seen only by comparing `Release` with the line of the start before.

#### Campus Virtual: a write that didn't end well

A write answers with the page read again. What a client may conclude from anything else (#176):

| Answer | The write | The client |
|---|---|---|
| 502 `campus-virtual-written` | was made; only reading the page again failed | shows it as done, never sends it again, loads the page again |
| 502 `campus-virtual-written` with `differs` (a questionnaire) | was made, and Campus Virtual shows other answers than were sent for these question ids | says so with the `detail`, never sends it again, offers the questionnaire on Campus Virtual |
| 502 `campus-virtual-unavailable` with `mayBeWritten: true`, a dropped connection, nginx's own 502 or 504 (`mayBeWritten: true` too) | not known | looks first (loads the page), sends again only when it isn't there |
| 502 `campus-virtual-unavailable` without it, `campus-virtual-error`; 504 from the API; any 4xx | wasn't made (a hand-in's 422 with `changed: true` aside) | may send it again |

**`mayBeWritten: true` on any of these** means that part of it is there: a quiz's "next" saves the page's answers, then moves, and only
the move failed (#182). Load the page again.

<a id="kept-courses"></a>
#### Campus Virtual: what is kept for ten minutes

Almost every screen needs the student's courses, and Campus Virtual takes 0.3 to 1.4 s to say them. So the list, the courses' details (category,
text, teaching staff) and the student's cohort are kept in memory for **10 minutes** (`CampusVirtualKept`, #210), for that student alone, and
used by the courses list (with `fresh=false`), announcements, sign-ups, people and conversations, a discussion's teacher labels, and the poller.
Requests at the same moment share one read; a screen never waits for the poller's.
- **Read again:** `GET …/courses` without `fresh=false`; after 10 minutes; when the student connects or disconnects; and after any change they make
  through the API, except messages (their progress in a course may have moved).
- **A read that began before a change isn't kept** (#264): it may be of before.
- **It never says no.** It doesn't decide whether a change is allowed, and a course that isn't in it is looked for in a fresh list before the answer
  is 404. What a student just enrolled in is therefore missing at most from a screen opened with `fresh=false`, for 10 minutes.
- The same way for the deadlines that the timeline leaves out: the assignments, and what is handed in per course. The timeline itself is always read
  now. An assignment of that kind handed in on Campus Virtual's own site leaves the deadlines after 10 minutes at most.
- Only the fields the screens use are kept; nothing is written to disk.

<a id="kept-signups"></a>
**Sign-ups** (#219), the list of all courses: what a student picked in the group choices comes with one call, because joining an option puts them in its
course group and `core_group_get_course_user_groups` lists all their groups. Which groups are a group choice's options is the same for everybody: read
once, kept 6 hours for every student (the ids only: no name, count or pick; what a student sees comes from their own reads), and read again when
a student is in a group that no option has. The list itself is
kept 10 minutes for the student, for `fresh=false`; open or not is by now's clock, and any change they make through the API forgets it.
Its free places aren't in it: they are read when a sign-up is opened, always now.

<a id="kept-announcements"></a>
**Announcements** (#213) cost a call per course, and the poller reads them for every connected student anyway. The last read, the poller's or a
screen's, is kept in memory with its time (`asOf`), at most 50 per student, and `GET …/announcements?fresh=false` answers from it.
- **Read now instead:** without `fresh=false`; when there is no copy (just connected, or the API restarted); when it is older than the poller's interval
  for a student who isn't using the app (1 h); when the student's courses, as kept, have one the copy doesn't; for one course (`course=`) the copy
  doesn't have, or when the copy was cut at 50.
- While the student uses the app the poller reads them every 15 minutes, starting within a tick or so of their first request. So a copy from before
  they opened the app may be up to an hour old, and one after that 15 minutes.
- What they read since is not new in it (`campus_virtual_discussion_reads`), courses they left are not shown, and an announcement
  they were notified of between two reads is added to it.
- **A news forum without a discussion isn't asked**, by the screens or the poller: Campus Virtual's list of forums says how many each has
  (`numdiscussions`).

#### Campus Virtual: limits and timeouts

UPT's server isn't ours to load, and one student's use must not slow another's. Everything here is per process (stage and
prod each have theirs). When more calls want to go than the cap allows, they **take turns** (`CampusVirtualTurns`): what a
student is waiting on having done something (saves, sends, uploads, everything in a quiz attempt) before screens that load,
before the poller's checks, by weight (8 : 4 : 1), so nothing starves and no turn is left unused; and within each, one call
per student in rotation.

| Limit | Value | When it is reached, the student sees |
|---|---|---|
| Calls to Campus Virtual, everyone's together | 8 a second | the request takes longer: its calls wait their turn |
| One web service call, its wait included | 20 s | 502 `campus-virtual-unavailable`: "Campus Virtual can't be reached" |
| Connections for calls and uploads, everyone's | 16 | the call waits for one, within its 20 s |
| Connections for downloads, everyone's | 16 | the file starts later; after 20 s without starting, 502 `campus-virtual-unavailable` |
| One student's reads at once | 4 | the fifth waits for a place |
| One student's writes and quiz calls at once | 4 | the fifth waits; reads and downloads never hold these up |
| One student's downloads at once | 3 | the fourth waits for a place |
| Waiting for a place | 20 s | 429 `rate-limited` with `Retry-After: 5` |
| One student's Campus Virtual requests | 60, then 30 a minute (files: 120, then 120 a minute) | 429 `rate-limited` with `Retry-After` |
| A request, until its write to Campus Virtual begins | 30 s | 504: "The request took longer than 30 s"; nothing was written |
| A write to Campus Virtual that began | 20 s, whatever the request took or whether the client is still there | 502 `campus-virtual-unavailable` with `mayBeWritten: true` |
| Reading the page again after a write that was made | 25 s | 502 `campus-virtual-written` |
| A request with files to hand in or attach, each upload included | 5 min | 504, or 502 when it is Campus Virtual that doesn't finish |
| A download, start to end | 30 min | the download breaks off; players and browsers ask for the rest |
| A download that stands still | 60 s | the same |

**Threat model (agreed in #86):** a leaked database, backup or table read gives only ciphertext. Whoever takes over the
API or the Pi can use the tokens; the egress guard (only cv.upt.ro) and the usage log are the limits.

**Testing writes:** only against a throwaway Moodle of your own (Moodle 5.2, as cv.upt.ro), never a real student's
coursework: run the API with `CampusVirtual__BaseUrl` pointing at it. The tests use a fake Moodle (`FakeMoodle`) with
cv.upt.ro's answer shapes.

## Timetable

The AC faculty's timetable for a semester (CampusPulse-ro/api#5), loaded by a one-off import:
[docs/timetable-import.md](docs/timetable-import.md). Every endpoint needs sign-in: the faculty shares
these files with UPT accounts only. Dates are Romanian dates. The API expands the weekly slots into
dates itself (teaching weeks, the break, non-teaching days, each slot's weeks), so no client handles
week parity. What is the same for everyone comes from memory and is reloaded after an import (see
[Timetable cache](#timetable-cache)); answers carry an `ETag` (see [HTTP caching](#http-caching)).

- `GET /semesters/current`: the teaching weeks with their dates, non-teaching days (`reason`), the breaks
  (`from`, `to`, `name`, null when unnamed), today and its teaching week. Calendar names come as `{ ro, en }`:
  show the one of the UI language (`en` repeats `ro` when the timetable gives no English name).
- `GET /timetable/programmes?semesterId=`: programmes → years → study groups, to pick a group from: the current semester's, or another's.
- `GET /me/settings` / `PUT /me/settings` `{ studyGroupId }` (null clears it): the student's group.
  400 for a group that doesn't exist, 404 without an account.
- `GET /timetable/groups/{id}/choices`: the group's subjects, by name, each with the slots it's offered
  at. All of them, so a client can give each of a student's subjects its own colour:
  - `fixed` (everyone in the group has it: nothing to choose, no slots);
  - `optional` (opt in, then pick a slot);
  - `pickSlot` (everyone has it, at a time they pick: most master labs).
- `GET /me/subjects`, `PUT /me/subjects/{subjectId}` `{ offeredSlotId }` (null: taking it, no slot
  picked yet), `DELETE /me/subjects/{subjectId}`. 400 for a subject with nothing to choose or an
  offer of another subject.
- `GET /me/timetable?from=&to=`: the student's classes, both dates included, at most 31 days,
  defaulting to today. That's their group's classes, minus optional subjects they didn't choose,
  plus the offered slots they picked; plus the notes of their year (sport, tutoring hours, rotas
  written out).
- `GET /timetable/groups/{id}?from=&to=`: a group's classes, optional subjects included (`optional`).
- Both have `importedAt` (#246): when the workbook of the group's timetable was last loaded. That is how old the classes are, however
  fresh the answer: a client shows this date, not the time of its request. The same workbook again isn't loaded, so it keeps its date.
- `GET /rooms`, `GET /rooms/{code}/timetable?date=`: everything in a room on a date, grid slots and
  offered slots.
- **Where a room is** (CampusPulse-ro/api#66): every room (`location`) and every class (`roomLocation`) carries its
  building and floor, see [Room locations](#room-locations).

Clients: read the student's group from `GET /me/settings` after `POST /me`. With no group, send them to
the picker. With `noLongerOffered` (a newer timetable doesn't have it) or `fromAnotherSemester` (the current
semester doesn't have it), ask them to pick again; on any screen of a week, `pickGroupAgain` in the timetable's body
says the same of the days it shows. A chosen subject with `noLongerOffered` is shown as such, and one with
`fromAnotherSemester` isn't this semester's.

**From one semester to the next** (#187), dates decide, not the moment of the import:
- A student's group is a place: programme, year, series, group and subgroup. **Each date has the classes of the group in that
  place in the date's own semester**, within one academic year (`TimetableSnapshot.GroupIn`). Importing semester 2 early takes
  nothing from semester 1, and nothing is written for the students. `GET /me/settings` gives the group of the current semester
  (the one that contains today, else the next; `semesterId`), so the choices an app shows are that semester's.
- **A student whose place the new semester doesn't have is asked, never moved to a guess:** `fromAnotherSemester` in the settings,
  `pickGroupAgain` on the semester's days. In a new academic year that is everyone. `suggestedGroup` is the group to offer
  first, never to choose for them: the same programme, series, group and subgroup, a year of study up in a new academic year; else the only
  one with that number in another series, unless it was there beside theirs in the same academic year (those are other people).
- **Optional subjects and lab times are each semester's own.** Until a student chooses, those classes aren't in their timetable, so
  `chooseSubjects` says it, in the settings and on the semester's days, when their group has any (facultative ones count only for a student
  who took one in the semester before). It ends when they choose one (`PUT /me/subjects/{id}`) or say that they are done, also with none:
  `PUT /me/semesters/{semesterId}/subjects-answered` → **204**. Clients send that when the subjects step is saved.
- **The next semester can be settled before it begins**, without changing this one: `nextSemester` in the settings, once it is imported
  (`semesterId`, `number`, `startsOn`, `studyGroup`, `pickGroupAgain`, `suggestedGroup`, `chooseSubjects`). Its groups are
  `GET /timetable/programmes?semesterId=`; `PUT /me/settings` with one of them keeps it for that semester alone; its subjects are
  `GET /timetable/groups/{id}/choices` with its group, chosen as ever. Picking a group of the current semester replaces the one picked ahead for it, and
  `null` clears all.
- **Told once** (`StudyGroupNotices`), an inbox item and a push each, from two weeks before the semester (or when it is imported) to four weeks into it, between
  8:00 and 22:00: `target` `group` when it doesn't have their group, else `subjects` when there is something to choose. Not told: who has finished
  (the last year of a programme of several), whose programme isn't in the new timetable yet, and who picked their group less
  than a day ago (they are on their way through the subjects).
- **A class time that is gone is asked for again** (#247). When the faculty moves an offered class (a lab, an optional subject), the import takes the
  time the student had picked, and the class leaves their week. `GET /me/timetable` then lists the subject in `pickTimeAgain`
  (`subjectId`, `name`, `shortName`; empty when there is none), `GET /me/subjects` has `pickTimeAgain: true` on it, and the student gets one notice
  (`target` `subjects`), at any time of the semester. Any new `PUT /me/subjects/{id}` settles it, also one without a time. A subject chosen
  without a time never had one to lose, so it isn't listed.
- The import (and its `--dry-run`, which writes nothing) prints how many students have their group in the new semester, and
  which groups' don't, also when it is nobody. What a later import would
  take from the students of either semester counts as theirs.
Every class, subject and room entry carries `campusVirtualUrl`: the subject's course page on Campus Virtual
(cv.upt.ro), or null when it has none we know of. Link to it as given; don't build the URL.

### Room locations

Which building each room is in, and on which floor, so the apps can say "B528A: Electro B, floor 5" and open
directions (CampusPulse-ro/api#66). The data is curated by hand in [`data/rooms/`](data/rooms/README.md) (sources,
confidence, what still needs checking on site) and built into the API (`RoomLocations`): a correction is a change
there and a deploy, no import.

```jsonc
// RoomResponse (GET /rooms, and "room" in GET /rooms/{code}/timetable)
{ "code": "B528A", "capacity": null,
  "location": { "building": { "code": "ELECTRO-B", "name": "Clădirea Electro, corpul B", "shortName": "Electro B",
                              "address": "Bulevardul Vasile Pârvan 2, 300223 Timișoara",
                              "latitude": 45.747317, "longitude": 21.226218 },
                "buildingConfidence": "confirmed", "floor": 5, "floorConfidence": "confirmed" } }
// OccurrenceResponse (GET /me/timetable, GET /timetable/groups/{id}): "room": "B528A", "roomLocation": { … as above }
```

- `location` / `roomLocation` is **null** when the data doesn't place the room (unknown: `NOKIA`, `FAKELMANN`), or
  there is no room.
- `floor` is null when unknown (`floorConfidence` too); 0 is the ground floor.
- `buildingConfidence` / `floorConfidence`: `confirmed` (a source states it) or `likely` (deduced). Apps can say
  "probably floor 3" for a likely floor.
- The point is the building's main entrance where OpenStreetMap has one, else its centre (WGS84). Open directions with
  it (`geo:` / Apple Maps / Google Maps URLs). **Coordinates © OpenStreetMap contributors, ODbL**: a map showing them
  credits OpenStreetMap.

**Room codes.** The import writes a room as the timetables do (`B528A`, `303CP`, `SPM202`). Rooms written with their
building keep their own code: `OROLOGERIE-407`, `ASPC-A303`, `MPT-M102`, `MPT-A1` (not Chemistry's `A1`),
`SPM-CIDUCOS`, `FAKELMANN`; "MEC - M304" is `M304` and the typo `SMP205` is `SPM205`. An offer whose room is read
differently keeps its id and the students' picks, and a room no class uses any more is removed by the import.

## Database migrations

The schema is versioned with EF Core migrations in `src/CampusPulse.Infrastructure/Migrations/`
(ORM: EF Core 10 + Npgsql, snake_case names). A model change is committed together with its
migration.

```bash
dotnet tool restore     # dotnet-ef, pinned in dotnet-tools.json
dotnet ef migrations add <Name> --project src/CampusPulse.Infrastructure --startup-project src/CampusPulse.Api
```

- Make migrations on a development machine (ThorSPB or ThorSPC), never on the Pi.
- **A migration must keep working with the previous release:** expand first (add the new
  column or table), contract in a later release (drop the old one). A rollback restores the
  code, not the schema.
- `dotnet ef` creates the context with `DesignTimeDbContextFactory`, which takes the connection
  string from `ConnectionStrings__Postgres` in the environment. `migrations add`,
  `has-pending-model-changes` and building a bundle don't connect and need no value;
  `database update` and running a bundle do.
- To migrate the local Compose database:

  ```bash
  ConnectionStrings__Postgres="Host=localhost;Port=5434;Database=campuspulse;Username=campuspulse;Password=campuspulse_dev" \
    dotnet ef database update --project src/CampusPulse.Infrastructure --startup-project src/CampusPulse.Api
  ```
- CI runs `dotnet ef migrations has-pending-model-changes`: a model change without its
  migration fails the build.
- CI also builds a **migrations bundle** (`efbundle`, self-contained linux-arm64, artifact
  `campuspulse-efbundle`). Each deploy runs it against its environment's database, with the
  connection string from the environment (never in argv), before the new release goes live,
  so the Pi needs neither the SDK nor `dotnet-ef`.

## Logs

- **Stdout:** .NET's JSON console lines (journald on the Pi): UTC `Timestamp`, `LogLevel`,
  `Category`, `Message`, and `Scopes`, where every line logged during a request has its `RequestId`.
- **File:** when `Logging__File__Path` is set (the Pi's units set
  `/srv/campuspulse/logs/<env>/api.log`, the only folder the service can write), the same events
  also go to a file, at the same levels. It rolls at 10 MB and keeps 10 files: `api.log` first, then
  `api_001.log`, `api_002.log`… (the newest is the highest number; the oldest is deleted). The Pi's
  journald keeps logs in RAM only, so the file is what survives a reboot. Locally it's off unless
  you set it. Lines are Serilog's rendered compact JSON: `@t` (UTC time), `@m` (the message, with
  string values in quotes: `HTTP "GET" "/" responded 200 in 3.1 ms`), `@l`
  (the level, left out at Information), `@x` (an exception with its stack), `@i` (an id of the
  message template), then the event's properties (`RequestId`, `SourceContext` = the category,
  `StatusCode`…).
- **One line per request:** method, path (never the query string), status and duration. A passing
  `/health*` check (status below 400) is logged at Debug, since deploys and monitoring call them
  constantly; a failing one (a 503 readiness) at Information like any other request.
- **Request id:** a caller's `X-Request-Id` is kept if it's 1–64 characters of letters, digits,
  `.`, `_`, `-` or `:`; otherwise a new one is made. It is the request's `TraceIdentifier`, returned
  in `X-Request-Id` on every response (exposed to browser scripts through CORS), so a client's bug
  report can be matched to its log lines.
- **Errors:** an unhandled exception returns a ProblemDetails 500 with no exception details, whose
  `requestId` is the request id (and `traceId` the W3C trace id, for tracing tools); the exception
  and its stack trace are logged at Error.
- **Reading them on the Pi:** `journalctl -u campuspulse-api-stage -o cat | jq`, or the file, which
  follows the newest one:
  `sudo sh -c 'tail -F "$(ls -t /srv/campuspulse/logs/stage/api*.log | head -1)"' | jq -c '[."@t", ."@l", ."@m", .RequestId]'`.
  Look one request up with `sudo grep -h '"RequestId":"<id>"' /srv/campuspulse/logs/stage/api*.log | jq`.
- **Error reporting (Sentry):** not enabled. `Program.cs` marks where it would go; it would also need
  an allow rule in the Pi's network guard.

## Scaling and limits

What keeps the API fast and hard to abuse (CampusPulse-ro/api#58). Each part has tests; the numbers at the end were
measured.

### Behind nginx

nginx terminates TLS and proxies to the API on 127.0.0.1, so every connection comes from nginx. The API takes the
client's address and scheme from nginx's `X-Forwarded-For` and `X-Forwarded-Proto` (`ForwardedHeaders`), only from a
loopback proxy and only nginx's own hop: a client can't choose the address it is counted under, and the header from
anywhere else is ignored (`ProxyHeaders`).

Every error a browser can get carries the CORS headers (an answer without them reaches the web app as a CORS block, not as
its status): the API's own (problems, a 400 or 413 body, the exception handler's 500, a 429, the 401 of the token check)
because `UseCors()` runs before authentication, the rate limiter and the endpoints and sets them as the response starts
(`AuthCorsTests`); nginx's own (502 while the API restarts during a deploy, 504, 413 over a location's body limit) because
[`deploy/pi/nginx-campuspulse-errors.conf`](deploy/pi/nginx-campuspulse-errors.conf) answers them as JSON problems with
`Access-Control-Allow-Origin: *`, the request id and, on a 502, `Retry-After` (#108).

### Rate limits

ASP.NET Core's rate limiter with token buckets in memory (`RateLimitSetup`). A bucket holds *Burst* requests and gets
*PerMinute* back a minute, one at a time:

| Bucket | Counted per | Burst / per minute | Takes from |
|---|---|---|---|
| `SignedIn` | student (the account, or for a UPT Entra bearer its `oid`) | 100 / 100 | every request with a valid token, and every Campus Virtual file link whose signature holds (as its student) |
| `Anonymous` | client IP (an IPv6 address by its /64) | 300 / 300 | every request without one: readiness checks, the contract, refused tokens, `/auth/*`, file links whose signature fails |
| `Writes` | student, else IP | 30 / 30 | every POST, PUT, PATCH, DELETE outside `/auth`, first |
| `Auth` | client IP | 300 / 300 | every `/auth/*` request, first (instead of `Writes`: signing in is anonymous, and a campus's students, who open the app at the same minute, shouldn't share 30) |
| `Account` | student | 10 / 1 | `POST /me`, `DELETE /me`, `POST`/`DELETE /me/identities/upt-microsoft`, as well |
| `CampusVirtual` | student | 60 / 30 | every `/me/campus-virtual*` request, as well: each calls cv.upt.ro |
| `CampusVirtualFiles` | student | 120 / 120 | `/me/campus-virtual/files/*` and file links (`GET /campus-virtual/files/*`, counted as the link's student when its signature holds; one that fails only takes from `Anonymous`), instead of `CampusVirtual`: a viewer reads a PDF or a video in many ranges |

`POST /auth/email/start` is also limited to **20 an hour per client IP** (a fixed window, `RateLimits:EmailStart`), and
one email address to **3 codes per 15 minutes and 10 a day from one network, 20 a day in all**: that limit is in the database
(an address's row in `email_sign_in_codes`), so it holds across restarts and instances, and answers 429 `too-many-codes`
with `Retry-After` until the oldest counted code leaves the window. A code takes 5 wrong tries from one network, 10 in all.
The network (the client's IP, an IPv6 one's /64) is kept as a keyed hash, with the row, for a day after its last code. A campus
is one client IP: `RateLimits__EmailStart__Limit` goes to 200 once the email plan allows it (signing in with UPT needs no code).

- A refused request is a **429** ProblemDetails of type `rate-limited` with `Retry-After` (seconds), which browsers can
  read (CORS exposes it). The per-address code limit is `too-many-codes`.
  Clients wait that long before retrying.
- An invalid token counts as anonymous, so made-up `oid`s can't open buckets of their own. Writes are limited by
  method, so a new endpoint is covered without anyone remembering to, and checked first, so a refused write costs no
  read.
- `Anonymous` is larger because a campus or dorm network puts many students behind one address, and an expired
  token's 401 should reach the app (it signs the student out) rather than a 429.
- `GET /health` is exempt: answering it costs less than refusing it, and the web's status line must never show an
  outage that isn't one. `/health/ready` (it touches the database) is limited like any anonymous call.
- Logged as counts only, once a minute when there were any: `Rate limits refused 37 requests in the last minute (30
  signed in, 7 anonymous)`. Per route and per bucket they are in the [metrics](#metrics).
- The test notification keeps its own once-a-minute limit (see [Push notifications](#push-notifications)).
- **Limits:** the buckets live in one process. A restart empties them, and two instances would each count on their
  own: several instances need a shared store (Redis).

### Timetable cache

The timetable is the same for every student and changes only when `import-timetable` runs. `TimetableCache` keeps it
in memory as one read-only `TimetableSnapshot`: semesters and their calendars, programmes and groups, **each group's
weekly schedule** (its slots with subject, room and semester resolved), the choices of each year and each room's
classes. A request only turns weeks into dates.

- **Invalidation:** the snapshot is labelled with the newest `timetable_import_runs` id. An import is a separate
  process, but it writes its runs in the transaction that writes the timetable, so a new id means new data. The cache
  asks for the id at most every `TimetableCache__VersionCheckSeconds` (10 s; one indexed query) and loads the snapshot
  again when it changed: nine queries in one REPEATABLE READ transaction, so the data and its label come from the same
  database snapshot.
- After an import every instance serves it within 10 s. A read that looks for something the snapshot lacks makes the
  cache check sooner: at once for ids from the database (the group a student has, or just picked and the database
  confirmed), at most once a second for ids a client sent, so made-up ids can't make every request query the
  database. Changed data can be up to 10 s old.
- **One check at a time, and readers don't wait for it:** once a snapshot is in memory, only the request that starts a
  check waits for it (one small query); every other request is answered from memory meanwhile, so a slow database
  never stalls timetable reads. With nothing loaded yet, requests wait for the one load (no stampede).
- The check runs on the cache's own token with a 15 s timeout, so a client that goes away doesn't cancel it for the
  others.
- **Database down:** a check that can't reach the database keeps serving the snapshot in memory (one Warning) and
  tries again an interval later, so timetable reads keep working. With nothing loaded yet, a failed load fails the
  next second's requests at once instead of each trying again in turn.
- `GET /me/timetable` is **one query** (the student's account, group and choices, joined) plus the cached group
  schedule. The class reminders use the same snapshot. **Per-student data is never cached on the server**: a change
  shows on the next request.
- It holds every imported semester (today one: 129 groups, 743 slots).

### HTTP caching

- Every timetable and `/me` GET answers a weak `ETag` (a hash of its JSON) and **304 Not Modified**, with no body, to a
  matching `If-None-Match` (`HttpCaching`).
- Shared data not tied to today (a group's timetable for given dates, the choices, `/rooms`, a room on a given date):
  `Cache-Control: private, max-age=60`. It is the same for everyone but needs sign-in, so it is never `public`: no
  shared cache (a CDN, a proxy) may keep it.
- Shared data that depends on today's date (`/semesters/current`, `/timetable/programmes`, a timetable without dates):
  `private, no-cache`, so the browser asks each time (a 304 when nothing changed) and never shows yesterday after
  midnight.
- A student's own data (`/me…`): `private, no-store`, so a browser never writes it to its disk cache (a shared lab PC
  keeps nothing after sign-out). It still carries its `ETag`: a client that keeps its own copy can send
  `If-None-Match` and get a 304.
- Campus Virtual files (`/me/campus-virtual/files/{id}`, file links) too: `private, no-store`, because a page can't
  clear the browser's HTTP cache at sign-out, and each link is a new URL anyway. They carry Campus Virtual's `ETag`
  (readable through CORS), so a client keeps its own copies (the web app in Cache Storage, cleared at sign-out) and asks
  with `If-None-Match` (a 304 when the file hasn't changed).
- Everything else (writes, errors, health): `no-store`.

### Compression

Brotli or gzip, at the fastest level, when the client accepts it. nginx's `gzip` covers only HTML (its default
`gzip_types`), so the API compresses its own JSON. On for HTTPS: BREACH needs a page that makes the browser send
credentialed requests mixing attacker input with a secret, and this API takes bearer tokens only, never cookies.

### Security headers and request limits

- On every response, errors included (`SecurityHeaders`): `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`,
  `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; sandbox` (a PDF
  without the last three: Chrome's viewer doesn't open one in a sandbox), `Referrer-Policy: no-referrer`, and
  `Cache-Control: no-store` unless the endpoint sets its own. HSTS (one year) on HTTPS. No `Server` header.
- Request bodies up to `Limits__MaxRequestBodyBytes` (16 KiB; the largest real body is a push token, ~100 bytes),
  enforced by Kestrel: larger is a **413** ProblemDetails.
- A request running longer than `Limits__RequestTimeoutSeconds` (30 s) is cancelled and answered **504**
  ProblemDetails, so a request stuck on the database frees its connection. 30 s leaves room for the first request
  after a start (EF Core compiles its queries then) and for the test notification's 15 s push timeout.
- CORS allows only `Cors__AllowedOrigins__<n>`. Checked on the Pi (2026-11-23): prod `https://campuspulse.thorsp.net`
  and `https://campuspulse-web.pages.dev`; stage the staging and preview Pages sites and the local dev servers
  (`localhost:5173`, `:8081`). Browsers may reuse a preflight for 2 hours (`Access-Control-Max-Age`): every call carries
  `Authorization`, so every call would otherwise need an `OPTIONS` first. Scripts may read `X-Request-Id`,
  `Retry-After`, `ETag`, and for Campus Virtual files `Accept-Ranges`, `Content-Range` and `Content-Disposition` (pdf.js
  reads a file in ranges only when it can see them).

### Database

- **Indexes:** every query behind `/me/timetable`, the settings, the reminder sender and the rooms has an index path,
  checked with `EXPLAIN` on the stage database (with sequential scans off, since its tables are a few pages and the
  planner rightly reads them whole). The one gap was the cache's own version query, which now has
  `ix_timetable_import_runs_imported_at_id` (read backwards: one entry).
- Read paths use `AsNoTracking` (no change-tracking snapshots for rows that are only read).
- **Pool:** at most `Database__MaxPoolSize` (20; or the connection string's size when that setting is unset)
  connections per process instead of Npgsql's 100. Stage and prod share
  one Postgres with `max_connections = 100`, so a spike in both still leaves room for migrations, backups and psql. A
  request that finds all 20 busy waits for one (up to the connection string's `Timeout`).

### Metrics

OpenTelemetry metrics in Prometheus text format at `/metrics`, served **only** on a separate listener the API binds to
`127.0.0.1:<Metrics__Port>` itself, and only to loopback clients (`MetricsSetup`). nginx proxies the API's own port,
which has no `/metrics`; every other path on the metrics port is a 404. Off unless `Metrics__Port` is set.

- `http_server_request_duration_seconds` (request rate, latency and status per route), `aspnetcore_rate_limiting_requests_total`
  (429s by `aspnetcore_rate_limiting_result`), `campuspulse_timetable_cache_lookups_total{result="hit"|"miss"}` and
  `campuspulse_timetable_cache_load_duration_seconds`, `db_client_connection_count{db_client_connection_state="used"|"idle"}`
  and `db_client_connection_max` (the Npgsql pool; labelled with the connection string without its password),
  `db_client_operation_duration_seconds` (query time), `kestrel_*`, `http_client_*` (Microsoft sign-in, Expo),
  `dotnet_*` (GC, memory, thread pool).
- Read them on the Pi: `curl -s http://127.0.0.1:9093/metrics` (stage, once its env file sets `Metrics__Port=9093`).

### Measured

On ThorSPB (laptop, x64), API in Release on Kestrel against Postgres 18 in Docker with stage's timetable (743 slots,
129 groups, 78 rooms), signed in as one student whose group has 17 classes that week. Sign-in as in the tests (a local
signing key), rate limits off for throughput, logging at Warning. `oha`, 16 connections, 5 s warm-up, then 20 s. Before:
`main` at fc5ba5f. These are relative numbers; the Pi is slower.

| Endpoint | Before: requests/s | p95 | After: requests/s | p95 |
|---|---|---|---|---|
| `GET /timetable/programmes` | 835 | 23.8 ms | 13,142 | 2.0 ms |
| `GET /timetable/groups/{id}` (a week) | 411 | 46.9 ms | 13,596 | 2.1 ms |
| `GET /me/timetable` (a week) | 333 | 60.5 ms | 2,162 | 11.2 ms |
| `GET /rooms` | 3,829 | 6.5 ms | 19,505 | 1.5 ms |
| `GET /health` (no database) | 37,442 | 0.8 ms | 29,823 | 1.0 ms |

- **Cold vs cached:** loading the snapshot takes 370 ms in a fresh process (query compilation included) and 74 ms
  after an import in a warm one; the first request after an import took 80 ms, the next ones ~2 ms.
- **Compression** (Brotli): `/timetable/programmes` 21.2 KB → 3.2 KB, `/me/timetable` a week 7.3 KB → 1.4 KB and 31
  days 29.6 KB → 2.2 KB, `/rooms` 4.8 KB → 0.5 KB.
- **Limits** (defaults): one student calling `/me/timetable` as fast as 4 connections allow for 10 s got 115 answers
  (the burst of 100 plus the refill) and 74,571 429s; refusing costs no database work (p95 0.6 ms).
- Measured on the first version of this change; the review fixes after it don't touch the path of a cached read.
- `/health` is ~0.1 ms slower per request: the new middleware (forwarded headers, security headers, compression).

## Tests

```bash
dotnet test
```

Tests marked `[PostgresFact]` need a real Postgres. Point `CAMPUSPULSE_TEST_DB` at a server you
can create databases on (no database name in it). Their fixture, `PostgresAppFactory`, creates a
database of its own, migrates it, runs the app on it and drops it afterwards. For the Compose database:

```bash
docker compose up -d
CAMPUSPULSE_TEST_DB="Host=localhost;Port=5434;Username=campuspulse;Password=campuspulse_dev" dotnet test
```

Without the variable those tests show as **skipped**, with the reason. On CI (`CI=true`) they are
never skipped: CI runs a Postgres 18 service and sets the variable.

Formatting follows `.editorconfig`: run `dotnet format` before committing; CI fails on unformatted code.

CI (`.github/workflows/ci.yml`) checks formatting, builds with warnings as errors, checks for
pending model changes, runs the tests against Postgres, publishes the app and the migrations
bundle as artifacts, and builds the container image for `linux/amd64` and `linux/arm64`
without pushing it.

## Deploying

| | stage | prod |
|---|---|---|
| URL | https://campuspulse-api-stage.thorsp.net | https://campuspulse-api.thorsp.net |
| Deployed by | every merge to `main` (a green `CI` run) | a published GitHub Release `vX.Y.Z` |
| Used by | web PR previews and staging, mobile dev and preview builds | web production, mobile production builds |

- **Releasing:** publish a GitHub Release with a `vX.Y.Z` tag on a commit that is on `main` (only
  admins can create `v*` tags). The `Release` workflow builds it, attests the build and attaches
  `campuspulse-api.tar.gz` and `efbundle` (the migrations bundle); the Pi verifies the attestation and
  deploys exactly that version to prod. Pre-releases and drafts are never deployed.
  Cut one with `gh release create vX.Y.Z --target main --generate-notes`: the notes group merged PRs
  by label (`enhancement`/`feat`, `bug`, `dependencies`, the rest), configured in
  [`.github/release.yml`](.github/release.yml). Label PRs so they land in the right group.
- **Rolling back:** on the Pi, `campuspulse-deploy rollback prod` (or `stage`) switches to the
  healthy release before the live one. It restores code, not schema. To roll forward again:
  `campuspulse-deploy prod <run-id> vX.Y.Z --force`.
- How the Pi side works and how it was set up: [`deploy/pi/README.md`](deploy/pi/README.md).
- There is no Dockerfile. Hosts that only run images get one from the SDK
  (`dotnet publish -t:PublishContainer`), multi-arch (`linux-x64` + `linux-arm64`) from the csproj:

  ```bash
  dotnet publish src/CampusPulse.Api -c Release -t:PublishContainer \
    -p ContainerRegistry=ghcr.io -p ContainerRepository=campuspulse-ro/campuspulse-api
  ```
