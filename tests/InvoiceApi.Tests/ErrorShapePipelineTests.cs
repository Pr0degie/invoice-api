using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using InvoiceApi.Exceptions;
using InvoiceApi.Middleware;
using InvoiceApi.Models;
using InvoiceApi.Models.Dtos;
using InvoiceApi.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace InvoiceApi.Tests;

// Which model-state keys MVC records, what the JWT handler and the router leave
// behind, and whether a body is written twice can't be seen from a service-level
// test. So — like RateLimitingTests — this runs the real configuration
// (AddApiControllers, UseErrorResponses, the rate-limit policies, JWT bearer with
// the app's validation settings) in an in-memory server, against a probe
// controller that binds the real request DTOs. No database, no Program startup.
public class ErrorShapePipelineTests : IAsyncLifetime
{
    private const string SigningKey = "error-shape-tests-signing-key-0123456789";
    private const string Issuer = "invoice-api-tests";
    private const string Audience = "invoice-api-tests-clients";

    private IHost _host = default!;
    private HttpClient _client = default!;

    public async Task InitializeAsync()
    {
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddApiControllers()
                        .ConfigureApplicationPartManager(parts =>
                        {
                            parts.ApplicationParts.Clear();
                            parts.ApplicationParts.Add(new AssemblyPart(typeof(ErrorShapeProbeController).Assembly));
                        });
                    services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                        .AddJwtBearer(opts =>
                        {
                            opts.MapInboundClaims = false;
                            opts.TokenValidationParameters = new TokenValidationParameters
                            {
                                ValidateIssuer = true,
                                ValidateAudience = true,
                                ValidateLifetime = true,
                                ValidateIssuerSigningKey = true,
                                ValidIssuer = Issuer,
                                ValidAudience = Audience,
                                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)),
                                ClockSkew = TimeSpan.Zero
                            };
                        });
                    services.AddAuthorization();
                    services.AddRateLimiter(RateLimiting.ConfigurePolicies);
                })
                .Configure(app =>
                {
                    app.UseErrorResponses();
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseRateLimiter();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                }))
            .StartAsync();
        _client = _host.GetTestServer().CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task ValidBody_IsUntouched()
    {
        var response = await PostJson("/probe/register",
            """{"email":"a@example.com","password":"long-enough","name":"Ada"}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(response)).GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task MissingRequiredFields_Return400_WithErrorAndCamelCaseFields()
    {
        var response = await PostJson("/probe/register", "{}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ErrorBody(response);
        body.GetProperty("error").GetString().Should().Be("validation_failed");
        FieldNames(body).Should().BeEquivalentTo("email", "password", "name");
        // The former problem-details members are gone
        body.TryGetProperty("title", out _).Should().BeFalse();
        body.TryGetProperty("type", out _).Should().BeFalse();
        body.TryGetProperty("status", out _).Should().BeFalse();
        body.TryGetProperty("traceId", out _).Should().BeFalse();
    }

    [Fact]
    public async Task InvalidNestedField_IsReportedUnderItsJsonPath()
    {
        var response = await PostJson("/probe/invoice",
            """
            {"senderName":"S","senderAddress":"A","recipientName":"R",
             "lineItems":[{"description":"Work","quantity":0,"unitPrice":10}]}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ErrorBody(response);
        body.GetProperty("error").GetString().Should().Be("validation_failed");
        FieldNames(body).Should().Equal("lineItems[0].quantity");
    }

    [Fact]
    public async Task WrongJsonType_IsReportedUnderItsJsonPath_WithoutParserDetails()
    {
        var response = await PostJson("/probe/invoice",
            """
            {"senderName":"S","senderAddress":"A","recipientName":"R",
             "lineItems":[{"description":"Work","quantity":"many","unitPrice":10}]}
            """);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain("System.").And.NotContain("LineNumber").And.NotContain("request");
        var body = JsonDocument.Parse(raw).RootElement;
        body.GetProperty("error").GetString().Should().Be("validation_failed");
        FieldNames(body).Should().Equal("lineItems[0].quantity");
    }

    [Fact]
    public async Task UnknownEnumValue_Returns400_WithTheField()
    {
        var response = await Send(HttpMethod.Patch, "/probe/status", """{"status":"Shipped"}""");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ErrorBody(response);
        body.GetProperty("error").GetString().Should().Be("validation_failed");
        FieldNames(body).Should().Equal("status");
    }

    [Fact]
    public async Task MalformedJson_Returns400_WithoutParserDetailsOrParameterName()
    {
        var response = await PostJson("/probe/register", """{"email": """);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain("LineNumber").And.NotContain("BytePosition").And.NotContain("dto");
        var body = JsonDocument.Parse(raw).RootElement;
        body.GetProperty("error").GetString().Should().Be("validation_failed");
        FieldNames(body).Should().NotBeEmpty();
    }

    [Fact]
    public async Task EmptyBody_Returns400_UnderTheBodyKey()
    {
        var response = await PostJson("/probe/register", "");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ErrorBody(response);
        body.GetProperty("error").GetString().Should().Be("validation_failed");
        FieldNames(body).Should().Equal("$");
    }

    [Fact]
    public async Task NonNumericQueryParameter_Returns400_WithTheParameter()
    {
        var response = await _client.GetAsync("/probe/list?page=abc");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ErrorBody(response);
        body.GetProperty("error").GetString().Should().Be("validation_failed");
        FieldNames(body).Should().Equal("page");
    }

    [Fact]
    public async Task WrongContentType_Returns415_WithErrorBody()
    {
        var response = await _client.PostAsync("/probe/register",
            new StringContent("email=a@example.com", Encoding.UTF8, "text/plain"));

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await Error(response)).Should().Be("Unsupported media type.");
    }

    [Theory]
    [InlineData("/nowhere")]
    [InlineData("/probe/item/not-a-guid")]
    public async Task UnknownRouteOrNonGuidId_Returns404_WithErrorBody(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Error(response)).Should().Be("Not found.");
    }

    [Fact]
    public async Task WrongMethod_Returns405_WithErrorBody()
    {
        var response = await _client.DeleteAsync("/probe/list");

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await Error(response)).Should().Be("Method not allowed.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-jwt")]
    public async Task MissingOrInvalidBearerToken_Returns401_WithErrorBody(string? token)
    {
        var response = await Get("/probe/secret", token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Error(response)).Should().Be("Unauthorized.");
        // The challenge header of the JWT handler survives
        response.Headers.WwwAuthenticate.Should().Contain(h => h.Scheme == "Bearer");
    }

    [Fact]
    public async Task ValidToken_PassesAuthentication()
    {
        var response = await Get("/probe/secret", ValidToken());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AuthenticatedButNotAllowed_Returns403_WithErrorBody()
    {
        var response = await Get("/probe/admin", ValidToken());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Error(response)).Should().Be("Forbidden.");
    }

    [Fact]
    public async Task BodylessControllerResult_GetsErrorBody_NotProblemDetails()
    {
        // AuthController answers Unauthorized() for a deleted account
        var response = await _client.GetAsync("/probe/gone");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var body = await ErrorBody(response);
        body.GetProperty("error").GetString().Should().Be("Unauthorized.");
        body.TryGetProperty("title", out _).Should().BeFalse();
    }

    [Fact]
    public async Task HandWrittenErrorBody_PassesUnchanged()
    {
        var response = await _client.GetAsync("/probe/conflict");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Error(response)).Should().Be("Email already in use.");
    }

    [Fact]
    public async Task DomainException_KeepsItsCode()
    {
        var response = await _client.GetAsync("/probe/demo");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Error(response)).Should().Be("demo_account_readonly");
    }

    [Fact]
    public async Task UnhandledException_Returns500_WithoutInternals()
    {
        var response = await _client.GetAsync("/probe/boom");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain("probe-secret").And.NotContain("Exception");
        JsonDocument.Parse(raw).RootElement.GetProperty("error").GetString()
            .Should().Be("An unexpected error occurred.");
    }

    [Fact]
    public async Task RateLimited_Returns429_WithExactlyOneErrorBody()
    {
        for (var i = 0; i < 5; i++)
            (await _client.GetAsync("/probe/limited")).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await _client.GetAsync("/probe/limited");

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await Error(response)).Should().Be("Too many requests.");
    }

    private static string ValidToken()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SigningKey"] = SigningKey,
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience,
            })
            .Build();

        return new JwtTokenService(config).GenerateAccessToken(new User
        {
            Id = Guid.NewGuid(),
            Email = "test@example.com",
            Name = "Test User",
            PasswordHash = "hash",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        }, Guid.NewGuid());
    }

    private Task<HttpResponseMessage> PostJson(string path, string json) => Send(HttpMethod.Post, path, json);

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string json) =>
        _client.SendAsync(new HttpRequestMessage(method, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

    private Task<HttpResponseMessage> Get(string path, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    // Every error: JSON content type and a non-empty string "error"
    private static async Task<JsonElement> ErrorBody(HttpResponseMessage response)
    {
        (response.Content.Headers.ContentType?.MediaType).Should().Be("application/json");
        var body = await Json(response);
        body.GetProperty("error").GetString().Should().NotBeNullOrEmpty();
        return body;
    }

    private static async Task<string?> Error(HttpResponseMessage response) =>
        (await ErrorBody(response)).GetProperty("error").GetString();

    private static IEnumerable<string> FieldNames(JsonElement body) =>
        body.GetProperty("errors").EnumerateObject().Select(p => p.Name).ToList();
}

// Stands in for the real controllers: same attributes, same request DTOs, no services.
[ApiController]
[Route("probe")]
public class ErrorShapeProbeController : ControllerBase
{
    [HttpPost("register")]
    public IActionResult Register([FromBody] RegisterDto dto) => Ok(new { ok = dto.Email.Length > 0 });

    [HttpPost("invoice")]
    public IActionResult Invoice([FromBody] CreateInvoiceRequest request) => Ok(new { ok = request.LineItems.Count > 0 });

    [HttpPatch("status")]
    public IActionResult Status([FromBody] UpdateStatusRequest request) => Ok(new { status = request.Status });

    [HttpGet("list")]
    public IActionResult List([FromQuery] int page = 1) => Ok(new { page });

    [HttpGet("item/{id:guid}")]
    public IActionResult Item(Guid id) => Ok(new { id });

    [HttpGet("secret")]
    [Authorize]
    public IActionResult Secret() => Ok(new { ok = true });

    [HttpGet("admin")]
    [Authorize(Roles = "admin")]
    public IActionResult Admin() => Ok(new { ok = true });

    [HttpGet("gone")]
    public IActionResult Gone() => Unauthorized();

    [HttpGet("conflict")]
    public IActionResult AlreadyThere() => Conflict(new { error = "Email already in use." });

    [HttpGet("demo")]
    public IActionResult Demo() => throw new ForbiddenException("demo_account_readonly");

    [HttpGet("boom")]
    public IActionResult Boom() => throw new InvalidOperationException("probe-secret");

    [HttpGet("limited")]
    [EnableRateLimiting(RateLimiting.AuthIp)]
    public IActionResult Limited() => Ok(new { ok = true });
}
