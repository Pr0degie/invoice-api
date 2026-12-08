namespace InvoiceApi.Services;

/// <summary>
/// Calendar day for business dates (issue/due/paid date, "today" for overdue and stats).
/// Invoices are German documents, so the day is the one in Europe/Berlin — never the
/// server clock, which runs in UTC inside the container (§ 14 UStG: Ausstellungsdatum;
/// around midnight UTC would otherwise stamp yesterday, on 1 January the old year).
/// Timestamps (CreatedAt, RevokedAt, …) stay UTC and don't go through this.
/// </summary>
public static class BusinessDate
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    public static DateOnly Today(TimeProvider? clock = null) => FromUtc((clock ?? TimeProvider.System).GetUtcNow());

    public static DateOnly FromUtc(DateTimeOffset utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, Zone).DateTime);

    /// <summary>
    /// Calendar day of a date query parameter (<c>?from=</c> / <c>?to=</c>). A plain date
    /// ("2026-12-08") binds as <see cref="DateTimeKind.Unspecified"/> and is the day
    /// the client means — taken as-is. <c>ToUniversalTime()</c> would read it as
    /// server-local time and, on a host east of UTC, slip to the day before. Values
    /// that carry an offset ("…Z", "…+01:00") keep their UTC day.
    /// </summary>
    public static DateOnly FromQueryValue(DateTime value) =>
        DateOnly.FromDateTime(value.Kind == DateTimeKind.Unspecified ? value : value.ToUniversalTime());
}
