using FluentAssertions;
using InvoiceApi.Models;
using InvoiceApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace InvoiceApi.Tests.Auth;

public class JwtTokenServiceTests
{
    private readonly JwtTokenService _sut;
    private readonly User _testUser;

    public JwtTokenServiceTests()
    {
        _sut = new JwtTokenService(BuildConfig());
        _testUser = new User
        {
            Id = Guid.NewGuid(),
            Email = "test@example.com",
            Name = "Test User",
            PasswordHash = "hash",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
    }

    [Fact]
    public void GenerateAccessToken_ShouldContainCorrectClaims()
    {
        var token = _sut.GenerateAccessToken(_testUser, Guid.NewGuid());

        token.Should().NotBeNullOrEmpty();

        var principal = Validate(token, BuildConfig());

        principal.FindFirst("sub")?.Value.Should().Be(_testUser.Id.ToString());
        principal.FindFirst("email")?.Value.Should().Be(_testUser.Email);
        principal.FindFirst("name")?.Value.Should().Be(_testUser.Name);
    }

    [Fact]
    public void GenerateAccessToken_ShouldHave15MinuteExpiry()
    {
        var before = DateTime.UtcNow;
        var token = _sut.GenerateAccessToken(_testUser, Guid.NewGuid());
        var after = DateTime.UtcNow;

        var handler = new JwtSecurityTokenHandler();
        var parsed = handler.ReadJwtToken(token);

        parsed.ValidTo.Should().BeOnOrAfter(before.AddMinutes(14));
        parsed.ValidTo.Should().BeOnOrBefore(after.AddMinutes(16));
    }

    [Fact]
    public void ExpiredToken_IsRejected()
    {
        // Build a service with 0-minute token lifetime
        var shortConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "invoice-api",
                ["Jwt:Audience"] = "invoiceflow",
                ["Jwt:SigningKey"] = "test-signing-key-for-unit-tests-only-32chars",
                ["Jwt:AccessTokenMinutes"] = "0"
            })
            .Build();

        var shortService = new JwtTokenService(shortConfig);
        var token = shortService.GenerateAccessToken(_testUser, Guid.NewGuid());

        // Small delay to ensure expiry
        Thread.Sleep(100);

        var act = () => Validate(token, shortConfig);
        act.Should().Throw<SecurityTokenExpiredException>();
    }

    [Fact]
    public void TamperedToken_IsRejected()
    {
        var token = _sut.GenerateAccessToken(_testUser, Guid.NewGuid());
        var tampered = token[..^5] + "XXXXX";

        var act = () => Validate(tampered, BuildConfig());
        act.Should().Throw<SecurityTokenInvalidSignatureException>();
    }

    [Fact]
    public void GenerateRefreshToken_ShouldBeUniqueEachTime()
    {
        var token1 = _sut.GenerateRefreshToken();
        var token2 = _sut.GenerateRefreshToken();

        token1.Should().NotBe(token2);
        token1.Should().HaveLength(88); // 64 bytes base64 = 88 chars
    }

    // ---

    // The parameters the API's bearer handler runs with (Program.cs)
    private static ClaimsPrincipal Validate(string token, IConfiguration config) =>
        new JwtSecurityTokenHandler { MapInboundClaims = false }
            .ValidateToken(token, JwtTokenService.ValidationParameters(config), out _);

    private static IConfiguration BuildConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "invoice-api",
                ["Jwt:Audience"] = "invoiceflow",
                ["Jwt:SigningKey"] = "test-signing-key-for-unit-tests-only-32chars",
                ["Jwt:AccessTokenMinutes"] = "15",
                ["Jwt:RefreshTokenDays"] = "30"
            })
            .Build();
}
