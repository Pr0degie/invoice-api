namespace InvoiceApi.Models;

public static class Money
{
    // Commercial rounding to whole cents: a half cent rounds away from zero
    // (0.825 -> 0.83, -0.825 -> -0.83). Math.Round's default is banker's rounding
    // (half to even), which would turn 0.825 into 0.82 — not what an invoice may show.
    // Every amount that ends up on an invoice goes through here, so the API response,
    // the TotalAmount snapshot, the PDF and the E-Rechnung can never disagree by a cent.
    public static decimal Round(decimal amount)
        => Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}
