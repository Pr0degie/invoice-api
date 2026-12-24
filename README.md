# invoice-api

REST API for creating invoices and exporting them as PDF plus German E-Rechnung (XRechnung / EN 16931) — built because every client eventually needs this and the existing solutions are either overpriced SaaS or a mess.

![CI](https://github.com/Pr0degie/invoice-api/actions/workflows/ci.yml/badge.svg)
![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-16-336791?logo=postgresql&logoColor=white)

---

## What it does

- Create invoices with line items (hourly, flat, per piece, per day)
- Assigns sequential invoice numbers at finalization (`2026-001`) — per user, per calendar year, never reused; drafts have no number
- Exports invoices as properly formatted A4 PDFs
- Generates a legally binding German **E-Rechnung** (XRechnung 3.0 / EN 16931, CII XML) per finalized invoice, archived immutably alongside the PDF (§ 19 → tax category E; Storno → type 384)
- Track status: Draft → Finalized → Paid, plus Storno (cancellation) invoices — overdue is derived from the due date, not stored
- List with paging, status filter and search (invoice number / recipient)
- JWT auth with rotating refresh tokens, e-mail verification and password reset — every query is scoped to the signed-in user
- Swagger UI out of the box (Development)

This is the backend of InvoiceFlow; the Next.js frontend lives in a separate repository.

## Stack

| Layer | Tech |
|---|---|
| Runtime | .NET 10 LTS / ASP.NET Core |
| Database | PostgreSQL + EF Core |
| PDF | QuestPDF |
| E-Rechnung | ZUGFeRD-csharp (XRechnung CII) |
| Logging | Serilog |
| Tests | xunit + FluentAssertions |
| Deploy | Docker + Coolify (Hetzner) |

---

## Getting started

**Prerequisites:** Docker. The .NET 10 SDK is only needed for `dotnet run` / `dotnet test`.

```bash
git clone https://github.com/Pr0degie/invoice-api
cd invoice-api

# API on :8080 + Postgres 16, Development mode, demo data seeded
docker compose up
```

Swagger UI: [http://localhost:8080/swagger](http://localhost:8080/swagger) — log in with the [demo account](#demo).

To run the API from source instead, start only the database and set the environment explicitly:

```bash
docker compose up -d db
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/InvoiceApi   # http://localhost:5000
```

Without `ASPNETCORE_ENVIRONMENT=Development` (PowerShell: `$env:ASPNETCORE_ENVIRONMENT = "Development"`) the API starts in Production mode and stops with a configuration error — Production has no built-in signing key and no mail provider.

---

## API overview

### Auth endpoints (public)

```
POST   /api/auth/register              — create account (unverified) → 201 { message }; NO session
POST   /api/auth/login                 — sign in → { token, refreshToken, expiresAt, user }; 403 email_not_verified if unverified
POST   /api/auth/refresh               — rotate tokens → { token, refreshToken, expiresAt, user }
POST   /api/auth/logout                — revoke refresh token
POST   /api/auth/verify-email          — redeem the e-mailed verification link (24 h) → 204
POST   /api/auth/resend-verification   — re-send verification link → 200 { message } (always, generic)
POST   /api/auth/forgot-password       — request a reset link → 200 { message } (always, generic)
POST   /api/auth/reset-password        — set a new password via token (1 h) → 204 (revokes all refresh tokens)
POST   /api/auth/change-password       — change password when signed in, ends all other sessions → 204  [requires Bearer token]
GET    /api/auth/me                     — current user info  [requires Bearer token]
PATCH  /api/auth/me                     — update profile / tax data (tax IDs, § 19 flag, address, bank details)  [requires Bearer token]
DELETE /api/auth/me                     — delete the account  [requires Bearer token]
```

Registration does **not** log the user in: it creates an unverified account and
e-mails a verification link; login stays blocked (`403 email_not_verified`) until
`verify-email` is redeemed. `forgot-password` / `resend-verification` always return
the same generic `200` regardless of whether the address exists. In Development,
mails (incl. the link) are written to the log — no SMTP needed. See
[`docs/adr/0006`](docs/adr/0006-password-reset-and-email-verification.md).

`register`, `forgot-password` and `resend-verification` accept an optional
`locale` (`"de"` | `"en"`; anything else or absent → `de`). It localizes the mail
(subject + body) and is embedded as an explicit path segment in the link
(`{FRONTEND_BASE_URL}/{locale}/verify-email?token=…`, likewise `/reset-password`)
so next-intl (`localePrefix: "as-needed"`) lands the user on their own language.
The value is normalized against the allowlist before it touches the URL — never a
free string.

### Invoice endpoints (require Bearer token)

All `/api/invoices/*` endpoints return 401 without a valid JWT.
Invoices are isolated per user — each user only sees their own.

```
POST   /api/invoices                — create invoice (as Draft, no number yet)
GET    /api/invoices                — list (filter: ?status=Paid&page=1&pageSize=25 — also accepts the virtual ?status=Overdue)
GET    /api/invoices/stats          — dashboard KPIs (?from=<iso>&to=<iso>)
GET    /api/invoices/{id}           — get single invoice
PUT    /api/invoices/{id}           — edit invoice (drafts only, 409 otherwise)
POST   /api/invoices/{id}/finalize  — stamp issue date (today, or an optional earlier { issueDate } in the current year; a reopened invoice also in the year of its number), assign number, snapshot tax data, archive PDF + E-Rechnung XML (drafts only; requires seller phone + structured recipient address & email)
POST   /api/invoices/{id}/reopen    — reset Finalized → Draft for pre-dispatch corrections (audited, number retained; re-finalize reuses it)
POST   /api/invoices/{id}/cancel    — create a Stornorechnung, original becomes Cancelled (finalized only)
PATCH  /api/invoices/{id}/status    — mark paid / undo (Finalized ⇄ Paid only)
GET    /api/invoices/{id}/pdf       — download PDF (archived copy once finalized)
GET    /api/invoices/{id}/xml       — download E-Rechnung XML (XRechnung; finalized only, 409 for drafts)
DELETE /api/invoices/{id}           — delete draft (drafts only, 409 otherwise)
```

Full spec available via Swagger when running locally.

### Error responses

Every error — whichever part of the pipeline rejects the request — is JSON with
one shape:

```json
{ "error": "Invalid credentials." }
```

`error` is a human-readable sentence, or a stable code where a client has to
branch on it (`email_not_verified`, `demo_account_readonly`,
`invalid_or_expired_token`, `invalid_current_password`, `validation_failed`).
A refused finalize, reopen or cancel adds a `code` with the reason, e.g.
`recipient_country_unknown`, for clients that show their own text.
This includes the `401` for a missing or invalid Bearer token, `403`, unknown
routes (`404`), wrong method (`405`), wrong content type (`415`), rate limiting
(`429`) and unexpected failures (`500`, always the generic
`An unexpected error occurred.` — details go to the log only).

A request that fails validation or binding (limits, required fields, malformed
JSON, a non-numeric `page`) additionally names the offending fields, keyed by
the JSON names the client sent (`$` = the body as a whole):

```json
{
  "error": "validation_failed",
  "errors": { "lineItems[0].quantity": ["The field Quantity must be between 0.001 and 1000000."] }
}
```

### Example: register, verify, create invoice

```http
# 1. Register — creates an UNVERIFIED account and e-mails a verification link
POST /api/auth/register
Content-Type: application/json

{ "email": "tobias@example.com", "password": "supersecret", "name": "Tobias Dev" }

# Response: 201 { "message": "Registrierung erfolgreich. Bitte bestätigen Sie ..." }

# 2. Redeem the link from the e-mail (in Dev: printed to the log), then log in
POST /api/auth/verify-email   { "token": "<from link>" }        # → 204
POST /api/auth/login          { "email": "...", "password": "..." }
# Response: { "token": "<jwt>", "refreshToken": "...", ... }

# 3. Create invoice (use token from step 2)
POST /api/invoices
Authorization: Bearer <jwt>
Content-Type: application/json

{
  "senderName": "Tobias Dev",
  "senderAddress": "Musterstraße 1, 80331 München",
  "recipientName": "ACME GmbH",
  "recipientAddress": "Testweg 5, 10115 Berlin",
  "taxRate": 0.19,
  "currency": "EUR",
  "lineItems": [
    { "description": "Web Development", "quantity": 8, "unitPrice": 90, "unit": "h" },
    { "description": "Project Setup", "quantity": 1, "unitPrice": 150, "unit": "flat" }
  ]
}
```

```json
{
  "id": "3fa85f64-...",
  "number": null,
  "subtotal": 870.00,
  "taxAmount": 165.30,
  "total": 1035.30,
  "currency": "EUR",
  "status": "Draft",
  ...
}
```

---

## Demo

A demo user is seeded on the first startup (empty database) when `Seed:Enabled=true` — the default in Development; Production needs the explicit `Seed__Enabled=true`, meant for the demo instance only:

| | |
|---|---|
| **Email** | `demo@invoiceflow.app` |
| **Password** | `DemoPass123!` |

Because the password is public, the demo account can't change its password or delete itself (`403 demo_account_readonly`), and `forgot-password` never sends it a reset link (same generic `200` as for an unknown address). Invoices and profile stay editable.

The demo account includes 16 invoices (15 plus one Stornorechnung) across 7 recipients, various statuses (Draft, Finalized — shown as "Open", some of them overdue — Paid, Cancelled), and 11 months of history — enough to make the dashboard stats meaningful.

---

## Running tests

```bash
dotnet test
```

374 tests covering service logic, totals, line-item ordering, number generation, finalize/cancel/reopen lifecycle (incl. issue-date stamping and number reuse after reopen), PDF + E-Rechnung XML archiving, PDF page breaks (a line item or the closing block never splits across pages), XRechnung generation (Kleinunternehmer / Regelbesteuerung / Storno golden cases), audit trail, user isolation, stats aggregation, auth flows (incl. e-mail verification, password reset, and anti-enumeration), the refresh-token cleanup rule, the fail-fast e-mail/SMTP startup validation, and the uniform `{ error }` shape of every error response (validation, 401/403, 404/405/415, 429, 500 — run through an in-memory server).

---

## Deployment

Deploy target is [Coolify](https://coolify.io) on a Hetzner VPS: point a Coolify application at this repo, it builds the `Dockerfile` and serves the container behind its proxy. The complete environment-variable checklist (API, frontend, Postgres) lives in [`docs/deploy.md`](docs/deploy.md).

The `Dockerfile` produces a minimal ASP.NET runtime image (~100MB), so it'll run anywhere that speaks Docker.

---

## Configuration

`appsettings.json`:

```json
{
  "ConnectionStrings": {
    "Default": "Host=...;Database=invoiceapi;Username=...;Password=..."
  }
}
```

Or via environment variable: `ConnectionStrings__Default`.

For the reset/verification e-mails set `FRONTEND_BASE_URL` (link host) and, to send
real mail, `Email__Provider=Smtp` + the `Email__Smtp*` vars — see [`.env.example`](.env.example).
Without them, Development uses a log-only mail sender. DB migrations run automatically on startup.

---

## Notes

Invoice numbers are assigned at finalization — sequential per user and calendar year (`2026-001`), never reused for another invoice. The sequence lives in the `InvoiceNumberSequences` table with the counter as an EF concurrency token, plus a unique `(UserId, Number)` index as a backstop. Drafts carry no number until finalized; a reopened invoice keeps its number and re-finalizing reuses it without touching the sequence (ADR 0003).

QuestPDF is used under the Community License — free for open source projects and commercial use below $1M annual revenue.

---

## License

MIT
