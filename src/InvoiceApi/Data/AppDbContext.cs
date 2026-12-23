using InvoiceApi.Models;
using Microsoft.EntityFrameworkCore;

namespace InvoiceApi.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<LineItem> LineItems => Set<LineItem>();
    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<UserToken> UserTokens => Set<UserToken>();
    public DbSet<InvoicePdf> InvoicePdfs => Set<InvoicePdf>();
    public DbSet<InvoiceXml> InvoiceXmls => Set<InvoiceXml>();
    public DbSet<InvoiceNumberSequence> InvoiceNumberSequences => Set<InvoiceNumberSequence>();
    public DbSet<InvoiceAuditEntry> InvoiceAuditEntries => Set<InvoiceAuditEntry>();

    public const string StornoPerInvoiceIndex = "IX_Invoices_CancellationOfId";

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Invoice>(e =>
        {
            e.HasKey(x => x.Id);
            // Every operation checks the status first and saves later. As the
            // concurrency token the status it was allowed on goes into the WHERE of
            // the UPDATE/DELETE, so a request that was overtaken in between (double
            // click on Finalize, edit during a finalization) can't write any more.
            // Application-managed like InvoiceNumberSequence.Counter: no column,
            // no stored row changes. Two requests that both see Draft are not told
            // apart by it — finalize and update lock the row for that
            // (InvoiceService.LockInvoiceAsync).
            e.Property(x => x.Status).IsConcurrencyToken();
            // Number is null while Draft; unique per user once assigned
            // (Postgres treats NULLs as distinct, so many drafts coexist).
            e.Property(x => x.Number).HasMaxLength(50);
            e.HasIndex(x => new { x.UserId, x.Number }).IsUnique()
             .HasDatabaseName("IX_Invoices_UserId_Number");
            e.Property(x => x.CancellationOfNumber).HasMaxLength(50);
            // Structured recipient (buyer) data for E-Rechnung — mirrors the
            // User address column lengths; nullable so drafts/legacy stay valid.
            e.Property(x => x.RecipientStreet).HasMaxLength(200);
            e.Property(x => x.RecipientPostalCode).HasMaxLength(20);
            e.Property(x => x.RecipientCity).HasMaxLength(100);
            e.Property(x => x.RecipientCountryCode).HasMaxLength(2);
            e.Property(x => x.RecipientEmail).HasMaxLength(256);
            e.Property(x => x.RecipientVatId).HasMaxLength(20);
            e.Property(x => x.BuyerReference).HasMaxLength(50);
            // SetNull so account deletion (user → invoices cascade) never trips over
            // the storno→original link; CancellationOfNumber keeps the reference text.
            e.HasOne<Invoice>()
             .WithMany()
             .HasForeignKey(x => x.CancellationOfId)
             .OnDelete(DeleteBehavior.SetNull);
            // At most one storno per invoice. CancelAsync checks the status first,
            // but two concurrent requests (double click) both read Finalized —
            // only the database can refuse the second one.
            e.HasIndex(x => x.CancellationOfId).IsUnique()
             .HasDatabaseName(StornoPerInvoiceIndex);
            e.Property(x => x.Currency).HasMaxLength(3);
            e.Property(x => x.TaxRate).HasPrecision(5, 4);
            e.HasMany(x => x.LineItems)
             .WithOne()
             .HasForeignKey(li => li.InvoiceId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(x => x.User)
             .WithMany(u => u.Invoices)
             .HasForeignKey(x => x.UserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.Property(x => x.TotalAmount).HasPrecision(18, 2);

            // composite index for stats queries (UserId always first)
            e.HasIndex(x => new { x.UserId, x.Status, x.IssueDate })
             .HasDatabaseName("IX_Invoices_UserId_Status_IssueDate");

            // don't store computed columns
            e.Ignore(x => x.Subtotal);
            e.Ignore(x => x.TaxAmount);
            e.Ignore(x => x.Total);
        });

        b.Entity<LineItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.UnitPrice).HasPrecision(18, 2);
            e.Property(x => x.Quantity).HasPrecision(18, 4);
            e.Ignore(x => x.Total);
        });

        b.Entity<User>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Email).IsRequired().HasMaxLength(256);
            e.HasIndex(x => x.Email).IsUnique();
            e.Property(x => x.Name).IsRequired().HasMaxLength(200);
            e.Property(x => x.PasswordHash).IsRequired();
            e.Property(x => x.DefaultSenderName).HasMaxLength(200);
            e.Property(x => x.DefaultSenderAddress).HasMaxLength(200);
            e.Property(x => x.TaxNumber).HasMaxLength(50);
            e.Property(x => x.VatId).HasMaxLength(20);
            e.Property(x => x.IsSmallBusiness).HasDefaultValue(true);
            e.Property(x => x.Street).HasMaxLength(200);
            e.Property(x => x.PostalCode).HasMaxLength(20);
            e.Property(x => x.City).HasMaxLength(100);
            e.Property(x => x.Country).HasMaxLength(100);
            e.Property(x => x.Phone).HasMaxLength(30);
            e.Property(x => x.Iban).HasMaxLength(34);
            e.Property(x => x.Bic).HasMaxLength(11);
            e.Property(x => x.BankName).HasMaxLength(100);
        });

        b.Entity<InvoicePdf>(e =>
        {
            e.HasKey(x => x.InvoiceId);
            e.HasOne(x => x.Invoice)
             .WithOne()
             .HasForeignKey<InvoicePdf>(x => x.InvoiceId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<InvoiceXml>(e =>
        {
            e.HasKey(x => x.InvoiceId);
            e.HasOne(x => x.Invoice)
             .WithOne()
             .HasForeignKey<InvoiceXml>(x => x.InvoiceId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<InvoiceAuditEntry>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Action).IsRequired().HasMaxLength(50);
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasIndex(x => new { x.InvoiceId, x.Timestamp });
            // No navigation on Invoice: the application only inserts. The trail is read
            // with SQL, no endpoint exposes it (ADR 0003, update 2026-12-23). Cascade is
            // safe: numbered invoices (the only ones with entries) cannot be deleted.
            e.HasOne<Invoice>()
             .WithMany()
             .HasForeignKey(x => x.InvoiceId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<InvoiceNumberSequence>(e =>
        {
            e.HasKey(x => new { x.UserId, x.Year });
            // Counter is the concurrency token — concurrent finalizations race on
            // the increment and the loser retries with a fresh number.
            e.Property(x => x.Counter).IsConcurrencyToken();
        });

        b.Entity<RefreshToken>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Token).IsRequired().HasMaxLength(256);
            e.HasIndex(x => x.Token).IsUnique();
            e.Property(x => x.ReplacedByTokenHash).HasMaxLength(256);
            e.HasOne(x => x.User)
             .WithMany(u => u.RefreshTokens)
             .HasForeignKey(x => x.UserId)
             .OnDelete(DeleteBehavior.Cascade);
            e.Ignore(x => x.IsRevoked);
        });

        b.Entity<UserToken>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.TokenHash).IsRequired().HasMaxLength(256);
            // Redemption looks tokens up by hash; the type disambiguates reuse.
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.UserId, x.Type });
            e.HasOne(x => x.User)
             .WithMany()
             .HasForeignKey(x => x.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
