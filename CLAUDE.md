# CLAUDE.md — invoice-api

ASP.NET Core 10 backend for InvoiceFlow. Frontend (Next.js) lives in `../invoiceflow/`.
Read top-to-bottom before touching code. §3 and §4 are non-negotiable.

---

## §1 Project

REST API for invoice management. Single-tenant per user (no orgs/teams).
PostgreSQL, JWT auth, QuestPDF for PDF generation, Serilog for structured logs.
Deployed via Coolify (Docker) on a Hetzner VPS. Frontend authenticates via credentials and gets a JWT + refresh token.

### Key facts

- **Single user owns their data.** Every query MUST filter by `UserId` from the JWT.
- **Invoice numbers are per-user scoped** — unique on `(UserId, Number)`, `NULL` while Draft.
  Assigned atomically at finalization: `{year}-{NNN}`, counter resets per year. See ADR 0002.
- **Enums serialize as strings** via `JsonStringEnumConverter`. Statuses: `Draft | Finalized | Paid | Cancelled`
  (`Overdue` is derived, `isOverdue`). Finalize/Storno/Reopen have dedicated POST endpoints, not status PATCHes.
- **Reopen (ADR 0003):** `POST /{id}/reopen` resets `Finalized → Draft` for pre-dispatch corrections —
  audited (`InvoiceAuditEntries`, append-only, read with SQL only — no endpoint), number retained, re-finalize reuses it without touching the sequence and may carry an issue date in the year of that number (a first finalization: current year only).
- **Line items carry a `Position` column** (zero-based input order). Every read path sorts by it — the PK is a Guid,
  so unsorted `Include`s return arbitrary order.
- **`GET /api/invoices` returns a flat array** — paginated via `?page` (default 1) / `?pageSize` (default 25, max 100),
  no envelope and no total count. Filter via query params only (`status`, `search`).

---

## §2 Tech & layout

| | |
|---|---|
| Framework | ASP.NET Core 10 LTS (Minimal hosting + Controllers) — see ADR 0007 |
| ORM | EF Core 10 + Npgsql |
| DB | PostgreSQL (Docker locally, Coolify-managed in prod) |
| Auth | `Microsoft.AspNetCore.Authentication.JwtBearer` + custom refresh-token store |
| PDF | QuestPDF |
| Logging | Serilog (to stdout; JSON structured in Production) |
| Testing | xUnit + EF Core InMemory/SQLite (service-level, no WebApplicationFactory; pipeline behaviour via an in-memory `TestServer` with the real configuration methods — `RateLimitingTests`, `ErrorShapePipelineTests`), 374 tests |

---

## §3 Commands

```bash
docker compose up                    # postgres + api on :8080 (Development env, Swagger enabled)
dotnet build                         # local build
dotnet test                          # full xUnit suite (374 tests must stay green)
dotnet ef migrations add <Name> --project src/InvoiceApi
dotnet ef database update --project src/InvoiceApi
```

Health: `GET /health` → 200. Swagger UI: `http://localhost:8080/swagger` (Development only).

---

## §4 Non-negotiable rules

- **User-isolation in every query.** `_db.Invoices.Where(i => i.UserId == userId)…`. No exceptions. Code review reject otherwise.
- **DTOs in, DTOs out.** Never accept or return EF entities directly. Mapping in the service layer.
- **Computed fields are server-authoritative.** `subtotal`, `taxAmount`, `total` for invoices and `total` for line items are computed in `InvoiceService` — ignore any value the client sends. Every cent amount is rounded with `Money.Round` (commercial, half away from zero) — never bare `Math.Round`, whose default is banker's rounding.
- **Status transitions are validated.** Only `Draft` invoices may be `PUT` or `DELETE`d (409 otherwise) — and a reopened draft (one that owns a `Number`) may never be deleted, only re-finalized (gap-free numbering). The `PATCH /status` endpoint enforces the legal transition set. `Invoice.Status` is an EF concurrency token: save status-dependent changes through `SaveUnlessOvertakenAsync`, so an overtaken request answers with the same 409 as the check. Finalize and update additionally lock the row (`LockInvoiceAsync`, Postgres only — no test in the suite can see it, so check changes there with parallel requests against a throwaway Postgres).
- **Per-user invoice numbers via `InvoiceNumberSequences`, not MAX/COUNT.** One sequence row per `(UserId, Year)`; the counter is an EF concurrency token, unique index `(UserId, Number)` as backstop. Assigned only at finalization — never reused. Don't refactor back to MAX or COUNT.
- **CORS via configuration.** `Cors:AllowedOrigins` array in appsettings, env override `Cors__AllowedOrigins__0` in prod. Optional preview-deploy origins via `Cors:PreviewOriginSuffix` (`SetIsOriginAllowed`).
- **Migrations are append-only.** Never edit a committed migration. Add a new one.
- **One error shape.** Every error response is JSON `{ "error": "<sentence or stable code>", "code"?: "<reason>" }` — never problem
  details, never an empty body. Throw the domain exceptions (`AppExceptions.cs`) or return `new { error = … }`;
  body-less results (`Unauthorized()`, 404 for unknown routes, 401/403 from auth, 415) get their body from
  `ErrorResponses.UseErrorResponses`, the 429 from the limiter's `OnRejected`. Validation/binding 400s are
  `{ error: "validation_failed", errors: { <camelCase field>: [messages] } }`. Unhandled exceptions become a generic
  500 — never put exception text into a response. Existing `error` strings are matched by the frontend: don't rename.
  A refusal of finalize/reopen/cancel also carries a `code` (second argument of the exception): the frontend translates
  it, so a new refusal there needs a code, its line in `../invoiceflow/docs/api-contract.md` and both message files.
- **Tests stay green.** PR doesn't ship if `dotnet test` is red.

---

## §5 Auth flow

````
POST /api/auth/register              { name, email, password }        → 201 { message }  (NO session)
POST /api/auth/login                 { email, password }              → AuthResponse | 403 email_not_verified
POST /api/auth/refresh               { refreshToken }                 → AuthResponse
POST /api/auth/logout                { refreshToken }                 → 204  (revokes the refresh token)
POST /api/auth/forgot-password       { email }                        → 200 { message }  (always, generic)
POST /api/auth/reset-password        { token, newPassword }           → 204  (revokes all refresh tokens)
POST /api/auth/verify-email          { token }                        → 204
POST /api/auth/resend-verification   { email }                        → 200 { message }  (always, generic)
POST /api/auth/change-password       { currentPassword, newPassword } → 204  (revokes the refresh tokens of all OTHER sessions)
GET   /api/auth/me                                                    → UserDto
PATCH /api/auth/me       { tax profile fields }                       → UserDto  (null = unchanged, "" = clear)
DELETE /api/auth/me                                                   → 204  (hard delete or anonymization, ADR 0005)
````

`AuthResponse = { token, refreshToken, expiresAt, user }`.
Access tokens: short-lived (15 min), `sid` = Id of the refresh token issued with it. Refresh tokens: 30 days, single-use, rotated on every refresh.
Refresh tokens stored in DB (`RefreshTokens` table) with `RevokedAt`. `RefreshTokenCleanupService`
(a `BackgroundService`, first run at startup) hard-deletes tokens expired/revoked longer than the
retention — options section `RefreshTokenCleanup`, defaults 6 h interval / 7 d retention.

- **E-mail verification (ADR 0006):** register creates the user `EmailVerifiedAt=null` and issues
  **no session** — it mails a 24 h verify link; login stays blocked (`403 email_not_verified`) until
  `verify-email` redeems it. Seed/existing users are verified (migration backfills `EmailVerifiedAt = CreatedAt`).
- **Password reset (ADR 0006):** `forgot-password` / `resend-verification` are anti-enumeration
  (always generic 200, dummy work on miss). Reset/verify tokens live in `UserTokens` — SHA-256-hashed,
  single-use, TTL (reset 1 h / verify 24 h), `Type` discriminator; same hardening as refresh tokens.
- **Mail:** `IEmailSender` — `SmtpEmailSender` (MailKit, `Email__Smtp*`) or `LogEmailSender`
  (default in Dev; Production must set `Email__Provider` to `Smtp` or `Log`, startup aborts otherwise). Links use `FRONTEND_BASE_URL`. **Delivery is decoupled
  from the request path:** services `IEmailQueue.Enqueue` (non-blocking); `EmailBackgroundService`
  (a `BackgroundService` draining a `System.Threading.Channels` queue) sends and logs failures
  instead of failing the request — so SMTP latency isn't an enumeration oracle and a mail outage
  can't 500 a register/reset. Tests assert over the queue double, not the sender.

---

## §6 API contract

The frontend's `docs/api-contract.md` is the canonical spec. **When changing endpoints or DTOs, update both:**
1. The backend code.
2. `../invoiceflow/docs/api-contract.md`.
3. The frontend refreshes `openapi.json` from the running backend's swagger and regenerates types from it via `npm run api:types`.

Never let the two drift.

---

## §7 Open follow-ups

These are tracked here so the next agent picks the right one:

- [ ] **Coolify staging deploy** — first production push to the Hetzner VPS. Env-var checklist: `docs/deploy.md`.
- [ ] **Swagger in Production** — currently disabled. Enable behind a flag (`Swagger:Enabled` config) for portfolio visibility.
- [ ] **Rate limiting** — per client IP for auth (5/min; refresh/logout 60/min), per user for `/api/invoices` (100/min),
  see `RateLimiting`. `GET`/`PATCH`/`DELETE /api/auth/me` carry no limiter yet.
- [ ] **Register reveals registered addresses** — `POST /register` answers 409 on a duplicate e-mail. Needs a
  decision: generic 201 + "you already have an account" mail (changes the contract; needs working SMTP).
- [ ] **CORS `PreviewOriginSuffix`** — plain `EndsWith` on the host. Unused on Coolify; remove or match a full label.
- [ ] **XRechnung currency** — `EInvoiceService` always writes EUR while `Currency` is free input (form: EUR/USD/CHF).
  Needs a decision: EUR only, or proper foreign-currency invoices (VAT amount in EUR, BT-6/BT-111).
- [ ] **Demo data never resets** — the demo account is protected (`demo_account_readonly`), its invoices/profile are not.
- [ ] **Backups** — Coolify scheduled Postgres backups to off-box storage + a documented restore drill (GoBD retention).
- [ ] **E-mail outbox** — delivery is queued in-process (`IEmailQueue`, no retry/persistence); a crash drops undelivered mail. If transactional/high-value mail is ever added, move to a durable outbox (persist in the triggering DB tx, worker delivers + marks sent, with retry). See ADR 0006 Consequences.

---

## §8 When in doubt — ask

A two-line clarification beats half a day of rework. Stop and ask when:
- A new endpoint would change the response shape of an existing one.
- A migration would touch existing rows (data migration vs schema migration).
- You're tempted to bypass `_db.Invoices.Where(i => i.UserId == userId)` for any reason.
