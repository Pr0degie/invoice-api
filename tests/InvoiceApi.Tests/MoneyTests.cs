using System.Globalization;
using FluentAssertions;
using InvoiceApi.Models;

namespace InvoiceApi.Tests;

public class MoneyTests
{
    [Theory]
    // exact half cents round away from zero — banker's rounding would give the lower value
    [InlineData("0.825", "0.83")]
    [InlineData("20.425", "20.43")]
    [InlineData("0.125", "0.13")]
    [InlineData("0.005", "0.01")]
    // odd digit before the half cent: both rounding modes agree
    [InlineData("0.835", "0.84")]
    // storno amounts mirror the original
    [InlineData("-0.825", "-0.83")]
    [InlineData("-20.425", "-20.43")]
    // everything that is not an exact half cent is unaffected
    [InlineData("0.8249", "0.82")]
    [InlineData("0.8251", "0.83")]
    [InlineData("39.90", "39.90")]
    [InlineData("0", "0")]
    public void Round_RoundsHalfCentsAwayFromZero(string amount, string expected)
    {
        var result = Money.Round(decimal.Parse(amount, CultureInfo.InvariantCulture));

        result.Should().Be(decimal.Parse(expected, CultureInfo.InvariantCulture));
    }
}
