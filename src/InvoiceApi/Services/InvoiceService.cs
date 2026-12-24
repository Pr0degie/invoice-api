using System.Text.RegularExpressions;
using InvoiceApi.Data;
using InvoiceApi.Exceptions;
using InvoiceApi.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace InvoiceApi.Services;

public interface IInvoiceService
{
    Task<InvoiceResponse> CreateAsync(CreateInvoiceRequest request, CancellationToken ct = default);
    Task<InvoiceResponse> GetAsync(Guid id, CancellationToken ct = default);
    Task<List<InvoiceResponse>> ListAsync(InvoiceStatus? status, bool overdueOnly, int page, int pageSize, string? search = null, CancellationToken ct = default);
    Task<InvoiceResponse> UpdateAsync(Guid id, CreateInvoiceRequest request, CancellationToken ct = default);
    Task<InvoiceResponse> UpdateStatusAsync(Guid id, InvoiceStatus newStatus, CancellationToken ct = default);
    Task<InvoiceResponse> FinalizeAsync(Guid id, DateOnly? issueDate = null, CancellationToken ct = default);
    Task<InvoiceResponse> ReopenAsync(Guid id, CancellationToken ct = default);
    Task<InvoiceResponse> CancelAsync(Guid id, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public class InvoiceService(AppDbContext db, ICurrentUserService currentUser, IPdfService pdf, IEInvoiceService einvoice, TimeProvider? clock = null) : IInvoiceService
{
    // Concurrent finalizations race on the sequence counter (concurrency token) or,
    // as a backstop, the unique (UserId, Number) index — losers retry with a fresh number.
    private const int MaxNumberingAttempts = 5;

    // Largest page a list request may ask for. MaxPage keeps (page - 1) * pageSize
    // inside int for every allowed page size.
    public const int MaxPageSize = 100;
    private const int MaxPage = int.MaxValue / MaxPageSize;

    private DateOnly Today() => BusinessDate.Today(clock);

    public async Task<InvoiceResponse> CreateAsync(CreateInvoiceRequest req, CancellationToken ct = default)
    {
        var today = Today();
        var userId = currentUser.CurrentUserId;

        ValidateServiceDates(req);

        var lineItems = req.LineItems.Select((li, index) => ToLineItem(li, index)).ToList();

        var subtotal = lineItems.Sum(li => li.Total);
        var taxRate = RoundToScale(req.TaxRate, TaxRateScale);
        var invoice = new Invoice
        {
            UserId = userId,
            Number = null, // assigned at finalization
            SenderName = req.SenderName,
            SenderAddress = req.SenderAddress,
            RecipientName = req.RecipientName,
            RecipientAddress = ComposeRecipientAddress(req),
            RecipientStreet = req.RecipientStreet,
            RecipientPostalCode = req.RecipientPostalCode,
            RecipientCity = req.RecipientCity,
            RecipientCountryCode = req.RecipientCountryCode,
            RecipientEmail = req.RecipientEmail,
            RecipientVatId = req.RecipientVatId,
            BuyerReference = req.BuyerReference,
            IssueDate = req.IssueDate ?? today,
            DueDate = req.DueDate ?? today.AddDays(14),
            ServiceDate = req.ServiceDate,
            ServicePeriodStart = req.ServicePeriodStart,
            ServicePeriodEnd = req.ServicePeriodEnd,
            TaxRate = taxRate,
            Currency = req.Currency.ToUpperInvariant(),
            Notes = req.Notes,
            LineItems = lineItems,
            TotalAmount = subtotal + Money.Round(subtotal * taxRate)
        };

        db.Invoices.Add(invoice);
        await db.SaveChangesAsync(ct);

        return invoice.ToResponse();
    }

    public async Task<InvoiceResponse> GetAsync(Guid id, CancellationToken ct = default)
    {
        var userId = currentUser.CurrentUserId;

        var invoice = await db.Invoices
            .Include(i => i.LineItems.OrderBy(li => li.Position))
            .FirstOrDefaultAsync(i => i.Id == id && i.UserId == userId, ct)
            ?? throw new NotFoundException($"Invoice {id} not found.");

        string? cancelledByNumber = null;
        if (invoice.Status == InvoiceStatus.Cancelled)
            cancelledByNumber = await db.Invoices
                .Where(i => i.CancellationOfId == id && i.UserId == userId)
                .Select(i => i.Number)
                .FirstOrDefaultAsync(ct);

        return invoice.ToResponse(cancelledByNumber);
    }

    public async Task<List<InvoiceResponse>> ListAsync(InvoiceStatus? status, bool overdueOnly, int page, int pageSize, string? search = null, CancellationToken ct = default)
    {
        var userId = currentUser.CurrentUserId;

        // Normalised here, not in the controller: page < 1 would become a negative
        // OFFSET (Postgres rejects it → 500), and a huge page overflows the offset
        // into a negative value as well.
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        page = Math.Clamp(page, 1, MaxPage);

        var query = db.Invoices.Include(i => i.LineItems.OrderBy(li => li.Position)).Where(i => i.UserId == userId);

        if (status.HasValue)
            query = query.Where(i => i.Status == status.Value);

        if (overdueOnly)
        {
            var today = Today();
            query = query.Where(i => i.Status == InvoiceStatus.Finalized
                && i.Type == InvoiceType.Invoice
                && i.DueDate < today);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(i =>
                (i.Number != null && i.Number.ToLower().Contains(term)) ||
                i.RecipientName.ToLower().Contains(term));
        }

        return await query
            .OrderByDescending(i => i.CreatedAt)
            // Tie-breaker: without a total order, rows sharing a CreatedAt could
            // repeat or go missing between two pages.
            .ThenByDescending(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(i => i.ToResponse(null))
            .ToListAsync(ct);
    }

    public async Task<InvoiceResponse> UpdateAsync(Guid id, CreateInvoiceRequest req, CancellationToken ct = default)
    {
        var userId = currentUser.CurrentUserId;

        ValidateServiceDates(req);

        await using var rowLock = await LockInvoiceAsync(id, userId, ct);

        // Load without Include to avoid navigation-collection proxy conflicts with InMemory provider.
        var invoice = await db.Invoices
            .FirstOrDefaultAsync(i => i.Id == id && i.UserId == userId, ct)
            ?? throw new NotFoundException($"Invoice {id} not found.");

        if (invoice.Status != InvoiceStatus.Draft)
            throw new ConflictException("Only draft invoices can be edited.");

        invoice.SenderName = req.SenderName;
        invoice.SenderAddress = req.SenderAddress;
        invoice.RecipientName = req.RecipientName;
        invoice.RecipientAddress = ComposeRecipientAddress(req);
        invoice.RecipientStreet = req.RecipientStreet;
        invoice.RecipientPostalCode = req.RecipientPostalCode;
        invoice.RecipientCity = req.RecipientCity;
        invoice.RecipientCountryCode = req.RecipientCountryCode;
        invoice.RecipientEmail = req.RecipientEmail;
        invoice.RecipientVatId = req.RecipientVatId;
        invoice.BuyerReference = req.BuyerReference;
        invoice.IssueDate = req.IssueDate ?? invoice.IssueDate;
        invoice.DueDate = req.DueDate ?? invoice.DueDate;
        invoice.ServiceDate = req.ServiceDate;
        invoice.ServicePeriodStart = req.ServicePeriodStart;
        invoice.ServicePeriodEnd = req.ServicePeriodEnd;
        invoice.Currency = req.Currency.ToUpperInvariant();
        invoice.TaxRate = RoundToScale(req.TaxRate, TaxRateScale);
        invoice.Notes = req.Notes;
        invoice.UpdatedAt = DateTimeOffset.UtcNow;

        // Replace line items via DbSet to avoid navigation-collection proxy conflicts.
        var old = await db.LineItems.Where(li => li.InvoiceId == id).ToListAsync(ct);
        db.LineItems.RemoveRange(old);

        var newItems = req.LineItems.Select((li, index) =>
        {
            var item = ToLineItem(li, index);
            item.InvoiceId = id;
            return item;
        }).ToList();
        db.LineItems.AddRange(newItems);

        var subtotal = newItems.Sum(li => li.Total);
        invoice.TotalAmount = subtotal + Money.Round(subtotal * invoice.TaxRate);

        await SaveUnlessOvertakenAsync(invoice, _ => new ConflictException("Only draft invoices can be edited."), ct);
        if (rowLock is not null)
            await rowLock.CommitAsync(ct);

        invoice.LineItems = newItems;
        return invoice.ToResponse();
    }

    // Draft never leaves via PATCH — finalization runs through FinalizeAsync, which
    // enforces the § 14 preconditions. Cancelled is only reachable via CancelAsync
    // (Storno). Paid→Finalized is the undo path for a mistaken payment mark.
    private static readonly Dictionary<InvoiceStatus, InvoiceStatus[]> AllowedTransitions = new()
    {
        [InvoiceStatus.Draft] = [],
        [InvoiceStatus.Finalized] = [InvoiceStatus.Paid],
        [InvoiceStatus.Paid] = [InvoiceStatus.Finalized],
        [InvoiceStatus.Cancelled] = [],
    };

    public async Task<InvoiceResponse> UpdateStatusAsync(Guid id, InvoiceStatus newStatus, CancellationToken ct = default)
    {
        var userId = currentUser.CurrentUserId;

        var invoice = await db.Invoices
            .Include(i => i.LineItems.OrderBy(li => li.Position))
            .FirstOrDefaultAsync(i => i.Id == id && i.UserId == userId, ct)
            ?? throw new NotFoundException($"Invoice {id} not found.");

        if (invoice.Type == InvoiceType.Cancellation)
            throw new ConflictException("Cancellation invoices cannot change status.");

        if (!AllowedTransitions[invoice.Status].Contains(newStatus))
            throw ForbiddenTransition(invoice.Status, newStatus);

        invoice.Status = newStatus;
        invoice.UpdatedAt = DateTimeOffset.UtcNow;

        if (newStatus == InvoiceStatus.Paid)
            invoice.PaidAt ??= Today();
        // Paid→Finalized keeps PaidAt so a Paid→Finalized→Paid round trip preserves the original date

        await SaveUnlessOvertakenAsync(invoice, current => ForbiddenTransition(current, newStatus), ct);
        return invoice.ToResponse();
    }

    private static ConflictException ForbiddenTransition(InvoiceStatus from, InvoiceStatus to) =>
        new(from == InvoiceStatus.Draft && to == InvoiceStatus.Finalized
            ? "Drafts are finalized via POST /api/invoices/{id}/finalize."
            : $"Cannot change status from {from} to {to}.");

    public async Task<InvoiceResponse> FinalizeAsync(Guid id, DateOnly? issueDate = null, CancellationToken ct = default)
    {
        var userId = currentUser.CurrentUserId;
        var today = Today();

        if (issueDate > today)
            throw new ValidationException("The issue date must not be in the future.", "issue_date_in_future");

        // Held until the commit below: the PDF and the XML are rendered from what is
        // loaded here, so no edit may change the draft in between.
        await using var rowLock = await LockInvoiceAsync(id, userId, ct);

        var invoice = await db.Invoices
            .Include(i => i.LineItems.OrderBy(li => li.Position))
            .FirstOrDefaultAsync(i => i.Id == id && i.UserId == userId, ct)
            ?? throw new NotFoundException($"Invoice {id} not found.");

        if (invoice.Status != InvoiceStatus.Draft)
            throw NotADraft(invoice.Status);

        EnsureIssueDateYearAllowed(issueDate, today, invoice.Number);

        if (invoice.ServiceDate is null && invoice.ServicePeriodStart is null)
            throw new ConflictException("A service date or service period is required to finalize (§ 14 Abs. 4 UStG).", "service_date_missing");

        var user = await db.Users.FindAsync([userId], ct);
        if (user is null || user.DeletedAt is not null) // anonymized account (ADR 0005) = gone
            throw new UnauthorizedException("User not found.");
        EnsureSenderProfileComplete(user);
        EnsureRecipientComplete(invoice);

        // E-Rechnung mandatory defaults (BR-DE-15 buyer reference, buyer country).
        invoice.BuyerReference = string.IsNullOrWhiteSpace(invoice.BuyerReference)
            ? "-"
            : invoice.BuyerReference.Trim();
        invoice.RecipientCountryCode = string.IsNullOrWhiteSpace(invoice.RecipientCountryCode)
            ? "DE"
            : invoice.RecipientCountryCode.Trim().ToUpperInvariant();
        EnsureCountriesKnown(user, invoice);

        // Ausstellungsdatum is the finalization date, not the draft's creation date —
        // a stale draft date would become the legal issue date on the archived PDF.
        // Payment terms travel with it: the draft's DueDate−IssueDate span (never
        // negative) is re-applied relative to the new IssueDate. Must happen before
        // AssignNumberAndSaveAsync — the invoice-number year derives from IssueDate.
        var paymentTermDays = Math.Max(0, invoice.DueDate.DayNumber - invoice.IssueDate.DayNumber);
        invoice.IssueDate = issueDate ?? today;
        invoice.DueDate = invoice.IssueDate.AddDays(paymentTermDays);

        // § 19 UStG: Kleinunternehmer invoices carry no VAT — enforced here, at the
        // legal fixation point, regardless of what the draft contained.
        if (user.IsSmallBusiness)
            invoice.TaxRate = 0m;
        invoice.IsSmallBusiness = user.IsSmallBusiness;
        invoice.TotalAmount = invoice.Total;
        invoice.Status = InvoiceStatus.Finalized;
        invoice.UpdatedAt = DateTimeOffset.UtcNow;

        await AssignNumberAndSaveAsync(invoice, user, invoice, NotADraft, ct);
        if (rowLock is not null)
            await rowLock.CommitAsync(ct);
        return invoice.ToResponse();

        static Exception NotADraft(InvoiceStatus _) => new ConflictException(
            "Only draft invoices can be finalized.", "invoice_not_draft");
    }

    // Deliberate, audited exception to invoice immutability (ADR 0003): a finalized
    // invoice that has NOT yet reached the recipient may be reset to Draft for
    // correction. The assigned number stays on the invoice and the sequence is
    // untouched — re-finalization reuses the number, so numbering stays gap-free.
    // Sent/booked documents are corrected via Storno + new invoice, never reopened.
    public async Task<InvoiceResponse> ReopenAsync(Guid id, CancellationToken ct = default)
    {
        var userId = currentUser.CurrentUserId;

        var invoice = await db.Invoices
            .Include(i => i.LineItems.OrderBy(li => li.Position))
            .FirstOrDefaultAsync(i => i.Id == id && i.UserId == userId, ct)
            ?? throw new NotFoundException($"Invoice {id} not found.");

        if (invoice.Type == InvoiceType.Cancellation)
            throw new ConflictException("Cancellation invoices cannot be reopened.", "cancellation_not_reopenable");

        if (invoice.Status != InvoiceStatus.Finalized)
            throw NotReopenable(invoice.Status);

        invoice.Status = InvoiceStatus.Draft;
        invoice.UpdatedAt = DateTimeOffset.UtcNow;

        // The archived PDF/XML no longer represents the (now mutable) draft — discard
        // both. A fresh render + XRechnung is archived at re-finalization.
        var archived = await db.InvoicePdfs.FindAsync([invoice.Id], ct);
        if (archived is not null)
            db.InvoicePdfs.Remove(archived);
        var archivedXml = await db.InvoiceXmls.FindAsync([invoice.Id], ct);
        if (archivedXml is not null)
            db.InvoiceXmls.Remove(archivedXml);

        db.InvoiceAuditEntries.Add(new InvoiceAuditEntry
        {
            InvoiceId = invoice.Id,
            UserId = userId,
            Action = InvoiceAuditActions.Reopened,
            Note = $"Invoice {invoice.Number} reset to draft for pre-dispatch correction; number retained."
        });

        await SaveUnlessOvertakenAsync(invoice, NotReopenable, ct);
        return invoice.ToResponse();

        static Exception NotReopenable(InvoiceStatus status) => status == InvoiceStatus.Draft
            ? new ValidationException("The invoice is already a draft.", "invoice_already_draft")
            : new ConflictException(
                $"Cannot reopen a {status} invoice — corrections go through Storno + new invoice.", "invoice_not_reopenable");
    }

    public async Task<InvoiceResponse> CancelAsync(Guid id, CancellationToken ct = default)
    {
        var userId = currentUser.CurrentUserId;
        var today = Today();

        var invoice = await db.Invoices
            .Include(i => i.LineItems.OrderBy(li => li.Position))
            .FirstOrDefaultAsync(i => i.Id == id && i.UserId == userId, ct)
            ?? throw new NotFoundException($"Invoice {id} not found.");

        if (invoice.Type == InvoiceType.Cancellation)
            throw new ConflictException("A cancellation invoice cannot be cancelled.", "cancellation_not_cancellable");

        if (invoice.Status != InvoiceStatus.Finalized)
            throw NotCancellable(invoice.Status);

        var user = await db.Users.FindAsync([userId], ct);
        if (user is null || user.DeletedAt is not null) // anonymized account (ADR 0005) = gone
            throw new UnauthorizedException("User not found.");

        var storno = new Invoice
        {
            UserId = userId,
            Type = InvoiceType.Cancellation,
            Status = InvoiceStatus.Finalized,
            SenderName = invoice.SenderName,
            SenderAddress = invoice.SenderAddress,
            RecipientName = invoice.RecipientName,
            RecipientAddress = invoice.RecipientAddress,
            // Storno inherits the original's structured buyer data so its XML validates.
            RecipientStreet = invoice.RecipientStreet,
            RecipientPostalCode = invoice.RecipientPostalCode,
            RecipientCity = invoice.RecipientCity,
            RecipientCountryCode = invoice.RecipientCountryCode,
            RecipientEmail = invoice.RecipientEmail,
            RecipientVatId = invoice.RecipientVatId,
            BuyerReference = invoice.BuyerReference,
            IssueDate = today,
            DueDate = today,
            ServiceDate = invoice.ServiceDate,
            ServicePeriodStart = invoice.ServicePeriodStart,
            ServicePeriodEnd = invoice.ServicePeriodEnd,
            TaxRate = invoice.TaxRate,
            IsSmallBusiness = invoice.IsSmallBusiness,
            Currency = invoice.Currency,
            CancellationOfId = invoice.Id,
            CancellationOfNumber = invoice.Number,
            LineItems = invoice.LineItems.Select(li => new LineItem
            {
                Description = li.Description,
                Quantity = -li.Quantity,
                UnitPrice = li.UnitPrice,
                Unit = li.Unit,
                Position = li.Position,
                DisplayMode = li.DisplayMode
            }).ToList(),
        };
        storno.TotalAmount = storno.Total;

        invoice.Status = InvoiceStatus.Cancelled;
        invoice.PaidAt = null;
        invoice.UpdatedAt = DateTimeOffset.UtcNow;

        db.Invoices.Add(storno);
        await AssignNumberAndSaveAsync(storno, user, invoice, NotCancellable, ct);
        return storno.ToResponse();

        static Exception NotCancellable(InvoiceStatus status) => status == InvoiceStatus.Paid
            ? new ConflictException("Paid invoices must be set back to Finalized before cancelling.", "invoice_paid")
            : new ConflictException("Only finalized invoices can be cancelled.", "invoice_not_finalized");
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var userId = currentUser.CurrentUserId;

        var invoice = await db.Invoices
            .FirstOrDefaultAsync(i => i.Id == id && i.UserId == userId, ct)
            ?? throw new NotFoundException($"Invoice {id} not found.");

        if (invoice.Status != InvoiceStatus.Draft)
            throw new ConflictException("Only draft invoices can be deleted.");

        // A reopened draft still owns its issued number. Deleting it would tear a
        // gap into the sequence (ADR 0002: numbers are never reused) — the only way
        // forward is re-finalizing (and cancelling via Storno if needed).
        if (invoice.Number is not null)
            throw new ConflictException(
                "This draft was finalized before and keeps its invoice number — it cannot be deleted. Re-finalize it (and cancel via Storno if needed).");

        db.Invoices.Remove(invoice);
        await SaveUnlessOvertakenAsync(invoice, _ => new ConflictException("Only draft invoices can be deleted."), ct);
    }

    // ---

    // Finalize and update take the invoice row for themselves, from before they load
    // it until they commit: whoever comes second waits and then sees the result of
    // the first (audit B-10). Without a commit, disposing the transaction rolls back.
    // The lock is a statement of its own on purpose. A query that waited for a row
    // lock re-reads only the locked row; joined line items would still come from
    // before the wait. The load that follows runs on a fresh snapshot.
    // Postgres only: the providers of the test suite (SQLite, InMemory) have no row
    // locks. There, and against the operations that don't lock, the concurrency
    // token on Status still decides.
    private async Task<IDbContextTransaction?> LockInvoiceAsync(Guid id, Guid userId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
            return null;

        var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "Invoices" WHERE "Id" = {id} AND "UserId" = {userId} FOR UPDATE""", ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    // Saves a change that was allowed for the status the invoice had when it was
    // loaded. If another request got there first (Status is the concurrency token),
    // the caller gets the answer the status check would have given a moment later:
    // `refuse` builds it from the status that is stored now.
    private async Task SaveUnlessOvertakenAsync(
        Invoice invoice, Func<InvoiceStatus, Exception> refuse, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            await ThrowIfOvertakenAsync(invoice, refuse, ct);
            throw;
        }
    }

    // Asks the database instead of reading the exception: which statement of the
    // batch trips first (the invoice row, a replaced line item, the primary key of
    // the PDF archive) depends on the order EF sends them in.
    private async Task ThrowIfOvertakenAsync(
        Invoice invoice, Func<InvoiceStatus, Exception> refuse, CancellationToken ct)
    {
        var entry = db.Entry(invoice);
        var stored = await entry.GetDatabaseValuesAsync(ct)
            ?? throw new NotFoundException($"Invoice {invoice.Id} not found.");

        var current = stored.GetValue<InvoiceStatus>(nameof(Invoice.Status));
        if (current != entry.Property(i => i.Status).OriginalValue)
            throw refuse(current);
    }

    // Scales of the numeric columns (see AppDbContext): Quantity numeric(18,4),
    // UnitPrice numeric(18,2), TaxRate numeric(5,4).
    private const int QuantityScale = 4;
    private const int UnitPriceScale = 2;
    private const int TaxRateScale = 4;

    // Amounts are normalised to their column scale before anything is computed
    // from them. Postgres rounds on write (half away from zero) — without this the
    // create/update response and the TotalAmount snapshot are calculated from
    // other values than every later read of the same invoice.
    private static decimal RoundToScale(decimal value, int scale)
        => Math.Round(value, scale, MidpointRounding.AwayFromZero);

    private static LineItem ToLineItem(CreateLineItemRequest li, int index) => new()
    {
        Description = li.Description,
        Quantity = RoundToScale(li.Quantity, QuantityScale),
        UnitPrice = RoundToScale(li.UnitPrice, UnitPriceScale),
        Unit = li.Unit,
        Position = index,
        DisplayMode = li.DisplayMode
    };

    private static void ValidateServiceDates(CreateInvoiceRequest req)
    {
        if (req.ServiceDate.HasValue && (req.ServicePeriodStart.HasValue || req.ServicePeriodEnd.HasValue))
            throw new ValidationException("Provide either a service date or a service period, not both.");
        if (req.ServicePeriodStart.HasValue != req.ServicePeriodEnd.HasValue)
            throw new ValidationException("A service period needs both a start and an end date.");
        if (req.ServicePeriodStart.HasValue && req.ServicePeriodEnd < req.ServicePeriodStart)
            throw new ValidationException("The service period end must not be before its start.");
    }

    // A first finalization draws its number from the sequence of the issue date's
    // year — a date in an earlier year would append to a sequence that is closed.
    // A reopened invoice keeps the number it has (ADR 0003), so the year of that
    // number is allowed as well: a 2026-xxx reopened in January keeps its 2026 date.
    private static void EnsureIssueDateYearAllowed(DateOnly? issueDate, DateOnly today, string? existingNumber)
    {
        if (issueDate is null || issueDate.Value.Year >= today.Year)
            return;

        var numberYear = NumberYear(existingNumber);
        if (issueDate.Value.Year == numberYear)
            return;

        throw numberYear is null || numberYear == today.Year
            ? new ValidationException("The issue date must be in the current year.", "issue_date_not_in_current_year")
            : new ValidationException(
                "The issue date must be in the current year or in the year of the invoice number.",
                "issue_date_not_in_number_year");
    }

    // "2026-001", or "INV-2026-0001" on invoices from before ADR 0002
    private static int? NumberYear(string? number)
    {
        var match = Regex.Match(number ?? "", @"^(?:INV-)?(\d{4})-\d+$");
        return match.Success ? int.Parse(match.Groups[1].ValueSpan) : null;
    }

    private static void EnsureSenderProfileComplete(User user)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(user.TaxNumber) && string.IsNullOrWhiteSpace(user.VatId))
            missing.Add("tax number or VAT ID");
        if (string.IsNullOrWhiteSpace(user.Street)) missing.Add("street");
        if (string.IsNullOrWhiteSpace(user.PostalCode)) missing.Add("postal code");
        if (string.IsNullOrWhiteSpace(user.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(user.Country)) missing.Add("country");
        // BT-42 seller contact telephone — mandatory for the E-Rechnung (BR-DE-2..7).
        if (string.IsNullOrWhiteSpace(user.Phone)) missing.Add("phone");

        if (missing.Count > 0)
            throw new ConflictException(
                $"Sender profile incomplete — missing: {string.Join(", ", missing)}. Complete your tax settings first.",
                "sender_profile_incomplete");
    }

    // Structured buyer data required for a valid E-Rechnung (XRechnung): buyer
    // electronic address BT-49 and postal address BR-DE-8/9. Enforced at the legal
    // fixation point so every finalized invoice can produce compliant XML.
    private static void EnsureRecipientComplete(Invoice invoice)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(invoice.RecipientEmail)) missing.Add("recipient email");
        if (string.IsNullOrWhiteSpace(invoice.RecipientStreet)) missing.Add("recipient street");
        if (string.IsNullOrWhiteSpace(invoice.RecipientPostalCode)) missing.Add("recipient postal code");
        if (string.IsNullOrWhiteSpace(invoice.RecipientCity)) missing.Add("recipient city");

        if (missing.Count > 0)
            throw new ConflictException(
                $"Recipient data incomplete for E-Rechnung — missing: {string.Join(", ", missing)}. Add the structured recipient address and email.",
                "recipient_incomplete");
    }

    // The XRechnung needs ISO country codes. An unrecognised value would end up as
    // DE there while the PDF prints the text as entered — two archived documents
    // of the same invoice that disagree.
    private static void EnsureCountriesKnown(User user, Invoice invoice)
    {
        if (!EInvoiceService.IsKnownCountry(user.Country))
            throw new ConflictException(
                $"Unknown country in the sender profile: \"{user.Country}\". Use the two-letter ISO code (e.g. FR) in your tax settings.",
                "sender_country_unknown");
        if (!EInvoiceService.IsKnownCountry(invoice.RecipientCountryCode))
            throw new ConflictException(
                $"Unknown recipient country code: \"{invoice.RecipientCountryCode}\". Use the two-letter ISO code (e.g. GB).",
                "recipient_country_unknown");
    }

    // The persisted free-text RecipientAddress column (used by the PDF and legacy
    // invoices) is composed from the structured fields when they're supplied,
    // falling back to whatever free text the request carried.
    private static string ComposeRecipientAddress(CreateInvoiceRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.RecipientStreet)
            && string.IsNullOrWhiteSpace(req.RecipientPostalCode)
            && string.IsNullOrWhiteSpace(req.RecipientCity))
            return req.RecipientAddress ?? "";

        var cityLine = $"{req.RecipientPostalCode} {req.RecipientCity}".Trim();
        var lines = new[] { req.RecipientStreet, cityLine, req.RecipientCountryCode }
            .Where(p => !string.IsNullOrWhiteSpace(p));
        return string.Join("\n", lines);
    }

    // Assigns the next sequential number to a Finalized invoice, renders and stores
    // its PDF, and saves everything in one SaveChanges (one DB transaction). Retries
    // on sequence-counter races and unique-index violations; inside the transaction
    // of FinalizeAsync, EF's savepoint undoes the failed attempt and keeps the lock.
    // A re-finalized invoice (reopened via ReopenAsync) already owns its number:
    // it is reused verbatim, the sequence stays untouched, and no retry is needed —
    // the unique (UserId, Number) slot is already ours.
    // `checkedInvoice` is the one whose status allowed the operation — the invoice
    // itself, or the original of a Storno; `refuse` as in SaveUnlessOvertakenAsync.
    private async Task AssignNumberAndSaveAsync(Invoice invoice, User user,
        Invoice checkedInvoice, Func<InvoiceStatus, Exception> refuse, CancellationToken ct)
    {
        var year = invoice.IssueDate.Year;
        var keepExistingNumber = invoice.Number is not null;

        // Usually null (reopen discards the archive), but overwrite defensively —
        // the archived PDF/XML must always show the finalized state being saved here.
        var archived = await db.InvoicePdfs.FindAsync([invoice.Id], ct);
        var archivedXml = await db.InvoiceXmls.FindAsync([invoice.Id], ct);

        for (var attempt = 1; ; attempt++)
        {
            if (!keepExistingNumber)
                invoice.Number = await ReserveNumberAsync(invoice.UserId, year, ct);

            var bytes = pdf.Generate(invoice, user);
            if (archived is null)
            {
                archived = new InvoicePdf { InvoiceId = invoice.Id, Data = bytes };
                db.InvoicePdfs.Add(archived);
            }
            else
            {
                archived.Data = bytes; // retry or re-finalize: replace with current render
                archived.CreatedAt = DateTimeOffset.UtcNow;
            }

            // Archive the legally binding XRechnung XML alongside the PDF — same
            // upsert + retry semantics; the invoice number is embedded in both.
            var xmlBytes = einvoice.Generate(invoice, user);
            if (archivedXml is null)
            {
                archivedXml = new InvoiceXml { InvoiceId = invoice.Id, Data = xmlBytes };
                db.InvoiceXmls.Add(archivedXml);
            }
            else
            {
                archivedXml.Data = xmlBytes;
                archivedXml.CreatedAt = DateTimeOffset.UtcNow;
            }

            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException ex) when (IsDuplicateStorno(ex))
            {
                // A concurrent request cancelled the same invoice first. Retrying
                // with the next number would only hit the same index again.
                throw new ConflictException("This invoice has already been cancelled.", "invoice_already_cancelled");
            }
            catch (DbUpdateException)
            {
                // Before the numbering retry: if the invoice itself was finalized or
                // cancelled meanwhile, another number would not help — it would be
                // reserved and rejected until the attempts run out as a 500.
                await ThrowIfOvertakenAsync(checkedInvoice, refuse, ct);

                if (keepExistingNumber || attempt >= MaxNumberingAttempts)
                    throw;

                // Lost the race for the number (concurrency token or unique index).
                // Drop our stale view of the sequence row and take the next one.
                var seqEntry = db.ChangeTracker.Entries<InvoiceNumberSequence>()
                    .FirstOrDefault(e => e.Entity.UserId == invoice.UserId && e.Entity.Year == year);
                if (seqEntry is not null)
                    seqEntry.State = EntityState.Detached;
            }
        }
    }

    public static bool IsDuplicateStorno(DbUpdateException ex) =>
        ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: AppDbContext.StornoPerInvoiceIndex
        };

    private async Task<string> ReserveNumberAsync(Guid userId, int year, CancellationToken ct)
    {
        var seq = await db.InvoiceNumberSequences.FindAsync([userId, year], ct);
        if (seq is null)
        {
            seq = new InvoiceNumberSequence { UserId = userId, Year = year, Counter = 0 };
            db.InvoiceNumberSequences.Add(seq);
        }

        seq.Counter++;
        return $"{year}-{seq.Counter:D3}";
    }
}

internal static class InvoiceMappings
{
    public static InvoiceResponse ToResponse(this Invoice i, string? cancelledByNumber = null)
    {
        var today = BusinessDate.Today();
        return new(
            i.Id,
            i.Number,
            i.Status,
            i.Type,
            i.Status == InvoiceStatus.Finalized && i.Type == InvoiceType.Invoice && i.DueDate < today,
            i.SenderName,
            i.SenderAddress,
            i.RecipientName,
            i.RecipientAddress,
            i.RecipientStreet,
            i.RecipientPostalCode,
            i.RecipientCity,
            i.RecipientCountryCode,
            i.RecipientEmail,
            i.RecipientVatId,
            i.BuyerReference,
            i.IssueDate,
            i.DueDate,
            i.ServiceDate,
            i.ServicePeriodStart,
            i.ServicePeriodEnd,
            i.PaidAt,
            i.Currency,
            i.TaxRate,
            i.IsSmallBusiness,
            i.Subtotal,
            i.TaxAmount,
            i.Total,
            i.LineItems.OrderBy(li => li.Position).Select(li => new LineItemResponse(
                li.Id, li.Description, li.Quantity, li.Unit, li.UnitPrice, li.Total, li.DisplayMode
            )).ToList(),
            i.Notes,
            i.CancellationOfId,
            i.CancellationOfNumber,
            cancelledByNumber,
            i.CreatedAt,
            i.UpdatedAt
        );
    }
}
