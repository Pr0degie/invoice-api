# ADR 0002 — Invoice immutability, sequential numbering, and PDF archiving

Status: accepted · Date: 2026-07-02 · Scope: invoice-api (Prompt 12 Part B)

## Context

The owner operates a registered German sole proprietorship under the
Kleinunternehmerregelung (§ 19 UStG). Invoices must carry the Pflichtangaben of
§ 14 Abs. 4 UStG and satisfy basic GoBD expectations: finalized invoices are
immutable, invoice numbers are sequential and unique, and the rendered PDF is
archived as-is. The previous model assigned numbers at creation, allowed a
`Draft → Sent → Paid/Overdue/Cancelled` workflow with a stored `Overdue`
status, and re-rendered PDFs from live data on every download.

## Decisions

### 1. Status model: `Draft → Finalized → Paid`, `Finalized → Cancelled` (Storno only)

- **`Finalized` replaces `Sent`.** The legally meaningful event is fixation
  (number assigned, content frozen), not the act of sending.
- **`Overdue` is no longer stored.** Overdue-ness is a function of the calendar
  (`Finalized ∧ DueDate < today ∧ unpaid`), not a state someone transitions
  into. It is exposed as a derived `isOverdue` flag and a virtual `Overdue`
  list filter. This removes an entire class of stale-state bugs.
- `PATCH /status` only covers `Finalized ⇄ Paid`. Finalization goes through
  `POST /{id}/finalize` (which enforces the legal preconditions); cancellation
  goes through `POST /{id}/cancel` (which issues the Stornorechnung). Neither
  state is reachable by plain status assignment.
- Migration remaps stored ints: `Sent(1) → Finalized(1)`, `Overdue(3) →
  Finalized(1)`, `Cancelled(4) → Cancelled(3)`.

### 2. Numbers assigned at finalization, atomically, per user and year

- `Number` is `NULL` while Draft ("Entwurf" in the UI). Format after
  finalization: `{year}-{counter:000}` (e.g. `2026-001`), counter resets per
  year, scoped per user.
- *Update 2026-12-23 (Tobi's decision, audit B-05):* the year is the one of the
  issue date, and an explicit issue date has to lie in the current year
  (Europe/Berlin) → 400 otherwise. Before, `0001-01-01` drew the number `1-001`
  and any earlier year's sequence could still grow. Exception for reopened
  invoices: ADR 0003, "Numbering".
- Source of truth is an `InvoiceNumberSequences (UserId, Year, Counter)` table.
  `Counter` doubles as an EF concurrency token: two concurrent finalizations
  conflict on `SaveChanges`, the loser retries with the next number (max 5
  attempts). The unique index on `(UserId, Number)` remains as a hard backstop.
  This works identically on Postgres and the EF InMemory test provider —
  `SELECT … FOR UPDATE` would not.
- *Update 2026-12-23 (Tobi's decision, audit B-02/B-03):* `Invoice.Status` is an
  EF concurrency token as well. A request that passed its status check but was
  overtaken before saving (two finalize requests, an edit or delete during a
  finalization) now gets the 409 the check would have given, instead of
  renumbering the invoice, changing it after the freeze or ending as a 500. No
  column and no stored row changes, the migration `InvoiceStatusConcurrencyToken`
  is empty. Two edits of the same draft both see `Draft` and stay
  last-write-wins; an edit that commits while a finalization has already read
  the draft is not caught either.
- *Update 2026-12-23 (Tobi's decision, audit B-10):* finalize and update lock the
  invoice row (`SELECT … FOR UPDATE`) from before they load it until they commit,
  so the two wait for each other. An edit that comes during a finalization gets
  the 409, one that comes first is in the archived PDF/XML, and two edits run one
  after the other. No migration, no row version. The numbering retry stays as it
  is and runs inside the same transaction. The lock exists on Postgres only; the
  test suite (InMemory, SQLite) cannot show it, it was checked with parallel
  requests against a throwaway Postgres 16. Reopen, cancel, delete and the status
  PATCH take no lock and rely on the `Status` token.
- Numbers are never reused; only Drafts (which have no number) can be deleted.
- Pre-existing invoices keep their legacy `INV-{year}-{NNNN}` numbers — a
  number, once issued, never changes. The formats cannot collide.

### 3. Corrections via Stornorechnung, never edits

`POST /{id}/cancel` creates a `Cancellation`-type invoice: own sequential
number, negated line items, snapshot reference to the original number
("Stornorechnung zu Rechnung 2026-003"), immediately `Finalized`. The original
becomes `Cancelled` (terminal). Paid invoices must first be un-marked
(`Paid → Finalized`) — cancelling a paid invoice implies a refund decision the
system should not take implicitly. A correction = Storno + new invoice.

### 4. PDFs archived as DB blobs at finalization

- The PDF is rendered **once**, at finalization (and at Storno creation), and
  stored in `InvoicePdfs (InvoiceId PK, Data bytea)`. `GET /{id}/pdf` serves
  the archived bytes for finalized invoices — never a re-render, so later
  changes to settings, layout code, or fonts cannot alter issued documents
  (GoBD).
- **Why a DB blob and not file storage:** the API deploys to Railway, whose
  container filesystem is ephemeral — files would silently vanish on redeploy.
  *(Update 2026-07-05: deploy target is now Coolify on Hetzner — container
  filesystems are equally ephemeral there, the reasoning is unchanged.)*
  A blob column keeps the archive inside the existing backup/restore unit
  (Postgres), keeps user-isolation trivial, and needs no new infrastructure.
  At one PDF (~40 KB) per finalized invoice of a single-tenant freelancer
  tool, blob size is a non-issue. Revisit (S3-compatible object storage) only
  if multi-tenant scale ever makes the DB the bottleneck.
- The blob lives in its own table so list/detail queries never touch it.
- Drafts render a live preview with an ENTWURF watermark (no archival).
  Invoices finalized before this feature have no archived PDF; the first
  download renders and persists one (backfill).
- § 19 UStG: at finalization the user's `IsSmallBusiness` flag is snapshotted
  onto the invoice, `TaxRate` is forced to 0, and the PDF carries the verbatim
  sentence "Gemäß § 19 UStG wird keine Umsatzsteuer berechnet." instead of a
  VAT line. Switching to Regelbesteuerung later is a settings toggle; already
  finalized invoices keep their snapshot.

## Consequences

- The frontend must treat `number` as nullable, use `finalize`/`cancel`
  endpoints instead of status PATches for those transitions, and derive
  overdue display from `isOverdue`.
- Stats semantics changed: `sentCount → finalizedCount`, `overdueCount` is
  due-date-derived, Cancellation invoices are excluded from aggregates.
- The Docker image must ship fonts (fontconfig + fonts-liberation); without
  them SkiaSharp renders text-less PDFs. Discovered during this work — the
  old on-the-fly PDFs had the same defect in containers.
  *Update 2026-07-17 (ADR 0007):* base image is Ubuntu 24.04 since the
  .NET 10 upgrade (Debian variants discontinued); same packages, same fix —
  font-embedded rendering re-verified in the container.
