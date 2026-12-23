using FluentAssertions;
using InvoiceApi.Data;
using InvoiceApi.Exceptions;
using InvoiceApi.Models;
using InvoiceApi.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace InvoiceApi.Tests;

/// <summary>
/// Two requests on one invoice: Invoice.Status is a concurrency token, so whoever
/// saves against a status that has moved on gets the same answer as if the requests
/// had come one after the other. Each request is its own context on a shared SQLite
/// database (real SQL with affected-row checks and rollback).
/// </summary>
public class InvoiceConcurrencyTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly List<AppDbContext> _contexts = [];
    private readonly Guid _userId = Guid.NewGuid();

    public InvoiceConcurrencyTests()
    {
        _connection.Open();
        var db = NewContext();
        db.Database.EnsureCreated();
        db.Users.Add(new User
        {
            Id = _userId,
            Email = "race@test.local",
            PasswordHash = "hash",
            Name = "Test User",
            TaxNumber = "143/262/12345",
            Street = "Musterstraße 1",
            PostalCode = "80331",
            City = "München",
            Country = "Deutschland",
            Phone = "+49 89 1234567",
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Finalize_WhenAnotherRequestFinalizedFirst_ConflictsAndKeepsTheNumber()
    {
        var id = await CreateDraft();
        var late = await RequestThatHasRead(id);

        var first = await ServiceOn(NewContext()).FinalizeAsync(id);
        var act = () => late.FinalizeAsync(id);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("Only draft invoices can be finalized.");
        await AssertFinalizedOnce(id, first.Number!);
    }

    [Fact]
    public async Task Finalize_WhenAnotherRequestFinalizesDuringTheRender_Conflicts()
    {
        // Both requests have seen "no archive yet": the loser collides on the
        // sequence row and on the primary key of InvoicePdfs, not only on Status.
        var id = await CreateDraft();
        InvoiceResponse? first = null;
        var pdf = new InterceptingPdfService(async () =>
            first = await ServiceOn(NewContext()).FinalizeAsync(id));

        var act = () => ServiceOn(NewContext(), pdf).FinalizeAsync(id);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("Only draft invoices can be finalized.");
        await AssertFinalizedOnce(id, first!.Number!);
    }

    [Fact]
    public async Task Refinalize_WhenAnotherRequestRefinalizesDuringTheRender_Conflicts()
    {
        // A reopened draft keeps its number and never enters the numbering retry
        var id = await CreateDraft();
        var number = (await ServiceOn(NewContext()).FinalizeAsync(id)).Number!;
        await ServiceOn(NewContext()).ReopenAsync(id);
        var pdf = new InterceptingPdfService(() => ServiceOn(NewContext()).FinalizeAsync(id));

        var act = () => ServiceOn(NewContext(), pdf).FinalizeAsync(id);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("Only draft invoices can be finalized.");
        await AssertFinalizedOnce(id, number);
    }

    [Fact]
    public async Task Update_WhenTheDraftWasFinalizedMeanwhile_ConflictsAndChangesNothing()
    {
        var id = await CreateDraft();
        var late = await RequestThatHasRead(id);

        await ServiceOn(NewContext()).FinalizeAsync(id);
        var act = () => late.UpdateAsync(id, BuildRequest() with
        {
            RecipientName = "Too late",
            LineItems = [new() { Description = "Too late", Quantity = 1, UnitPrice = 1m, Unit = "h" }],
        });

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("Only draft invoices can be edited.");
        var stored = await ServiceOn(NewContext()).GetAsync(id);
        stored.RecipientName.Should().Be("ACME GmbH");
        stored.LineItems.Should().ContainSingle().Which.Description.Should().Be("Web Development");
    }

    [Fact]
    public async Task Delete_WhenTheDraftWasFinalizedMeanwhile_ConflictsAndKeepsTheInvoice()
    {
        var id = await CreateDraft();
        var late = await RequestThatHasRead(id);

        await ServiceOn(NewContext()).FinalizeAsync(id);
        var act = () => late.DeleteAsync(id);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("Only draft invoices can be deleted.");
        (await NewContext().Invoices.AnyAsync(i => i.Id == id)).Should().BeTrue();
    }

    [Fact]
    public async Task UpdateStatus_WhenTheInvoiceWasCancelledMeanwhile_Conflicts()
    {
        var id = await CreateFinalized();
        var late = await RequestThatHasRead(id);

        await ServiceOn(NewContext()).CancelAsync(id);
        var act = () => late.UpdateStatusAsync(id, InvoiceStatus.Paid);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("Cannot change status from Cancelled to Paid.");
        (await NewContext().Invoices.SingleAsync(i => i.Id == id)).Status.Should().Be(InvoiceStatus.Cancelled);
    }

    [Fact]
    public async Task Cancel_WhenTheInvoiceWasPaidMeanwhile_ConflictsWithoutAStorno()
    {
        var id = await CreateFinalized();
        var late = await RequestThatHasRead(id);

        await ServiceOn(NewContext()).UpdateStatusAsync(id, InvoiceStatus.Paid);
        var act = () => late.CancelAsync(id);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("Paid invoices must be set back to Finalized before cancelling.");
        (await NewContext().Invoices.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Reopen_WhenTheInvoiceWasCancelledMeanwhile_ConflictsAndKeepsTheArchive()
    {
        var id = await CreateFinalized();
        var late = await RequestThatHasRead(id);

        await ServiceOn(NewContext()).CancelAsync(id);
        var act = () => late.ReopenAsync(id);

        (await act.Should().ThrowAsync<ConflictException>())
            .WithMessage("Cannot reopen a Cancelled invoice*");
        (await NewContext().InvoicePdfs.AnyAsync(p => p.InvoiceId == id)).Should().BeTrue();
        (await NewContext().InvoiceAuditEntries.AnyAsync()).Should().BeFalse();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private AppDbContext NewContext()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _contexts.Add(db);
        return db;
    }

    private InvoiceService ServiceOn(AppDbContext db, IPdfService? pdf = null)
        => new(db, new FakeCurrentUserService(_userId), pdf ?? new FakePdfService(), new FakeEInvoiceService());

    // A request that is past its status check: the tracked row is what every later
    // query in the same context returns, however far the database has moved on.
    private async Task<InvoiceService> RequestThatHasRead(Guid id)
    {
        var db = NewContext();
        await db.Invoices.Include(i => i.LineItems).SingleAsync(i => i.Id == id);
        return ServiceOn(db);
    }

    private async Task<Guid> CreateDraft() => (await ServiceOn(NewContext()).CreateAsync(BuildRequest())).Id;

    private async Task<Guid> CreateFinalized()
    {
        var id = await CreateDraft();
        await ServiceOn(NewContext()).FinalizeAsync(id);
        return id;
    }

    private async Task AssertFinalizedOnce(Guid id, string number)
    {
        var db = NewContext();
        var stored = await db.Invoices.SingleAsync(i => i.Id == id);
        stored.Status.Should().Be(InvoiceStatus.Finalized);
        stored.Number.Should().Be(number);
        (await db.InvoiceNumberSequences.SingleAsync()).Counter.Should().Be(1);
    }

    private static CreateInvoiceRequest BuildRequest() => new()
    {
        SenderName = "Tobias Dev",
        SenderAddress = "Musterstraße 1, 80331 München",
        RecipientName = "ACME GmbH",
        RecipientStreet = "Testweg 5",
        RecipientPostalCode = "10115",
        RecipientCity = "Berlin",
        RecipientEmail = "rechnung@acme.example",
        ServiceDate = BusinessDate.Today(),
        LineItems = [new() { Description = "Web Development", Quantity = 2, UnitPrice = 80m, Unit = "h" }]
    };

    public void Dispose()
    {
        _contexts.ForEach(c => c.Dispose());
        _connection.Dispose();
    }

    // Lets another request run to completion in the middle of a finalization,
    // between the archive lookup and the save. Only once: a retry renders again.
    private sealed class InterceptingPdfService(Func<Task> meanwhile) : IPdfService
    {
        private bool _done;

        public byte[] Generate(Invoice invoice, User user)
        {
            if (!_done)
            {
                _done = true;
                meanwhile().GetAwaiter().GetResult();
            }
            return new FakePdfService().Generate(invoice, user);
        }
    }
}
