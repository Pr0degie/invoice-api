using System.Text.Json;
using FluentAssertions;
using InvoiceApi.Exceptions;
using InvoiceApi.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace InvoiceApi.Tests;

public class ExceptionHandlingMiddlewareTests
{
    [Fact]
    public async Task OversizedBody_Returns413_WithErrorBody()
    {
        // Kestrel throws this when a body exceeds MaxRequestBodySize — it must not
        // surface as an unhandled application error (logged at Error on every hit)
        var ctx = await Run(new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge));

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        (await Error(ctx)).Should().Be("Request body too large.");
    }

    [Fact]
    public async Task DomainExceptions_KeepTheirStatusAndMessage()
    {
        var cases = new (Exception Exception, int Status)[]
        {
            (new ValidationException("invalid_or_expired_token"), StatusCodes.Status400BadRequest),
            (new UnauthorizedException("Invalid credentials."), StatusCodes.Status401Unauthorized),
            (new ForbiddenException("email_not_verified"), StatusCodes.Status403Forbidden),
            (new NotFoundException("Invoice not found."), StatusCodes.Status404NotFound),
            (new ConflictException("Only draft invoices can be edited."), StatusCodes.Status409Conflict),
        };

        foreach (var (exception, status) in cases)
        {
            var ctx = await Run(exception);

            ctx.Response.StatusCode.Should().Be(status);
            ctx.Response.ContentType.Should().StartWith("application/json");
            (await Error(ctx)).Should().Be(exception.Message);
        }
    }

    [Fact]
    public async Task Code_StandsNextToTheSentence_AndIsLeftOutWithoutOne()
    {
        var coded = await Run(new ConflictException("Only draft invoices can be finalized.", "invoice_not_draft"));
        var plain = await Run(new ConflictException("Only draft invoices can be edited."));

        (await Raw(coded)).Should().Be(
            "{\"error\":\"Only draft invoices can be finalized.\",\"code\":\"invoice_not_draft\"}");
        (await Raw(plain)).Should().Be("{\"error\":\"Only draft invoices can be edited.\"}");
    }

    [Fact]
    public async Task UnhandledException_Returns500_WithGenericErrorBody()
    {
        // Used to leave the middleware untouched: an empty 500 in Production
        var ctx = await Run(new InvalidOperationException("connection string Host=db;Password=hunter2"));

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        ctx.Response.ContentType.Should().StartWith("application/json");
        var raw = await Raw(ctx);
        raw.Should().NotContain("hunter2").And.NotContain("InvalidOperationException");
        JsonDocument.Parse(raw).RootElement.GetProperty("error").GetString()
            .Should().Be(ErrorResponses.Unexpected);
    }

    [Fact]
    public async Task ClientAbort_IsNotTurnedIntoAnErrorResponse()
    {
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        var ctx = new DefaultHttpContext { Response = { Body = new MemoryStream() }, RequestAborted = aborted.Token };
        var middleware = new ExceptionHandlingMiddleware(
            _ => throw new OperationCanceledException(), NullLogger<ExceptionHandlingMiddleware>.Instance);

        var act = () => middleware.InvokeAsync(ctx);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static async Task<DefaultHttpContext> Run(Exception exception)
    {
        var ctx = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var middleware = new ExceptionHandlingMiddleware(
            _ => throw exception, NullLogger<ExceptionHandlingMiddleware>.Instance);

        await middleware.InvokeAsync(ctx);
        return ctx;
    }

    private static async Task<string> Raw(DefaultHttpContext ctx)
    {
        ctx.Response.Body.Position = 0;
        using var reader = new StreamReader(ctx.Response.Body, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private static async Task<string?> Error(DefaultHttpContext ctx) =>
        JsonDocument.Parse(await Raw(ctx)).RootElement.GetProperty("error").GetString();
}
