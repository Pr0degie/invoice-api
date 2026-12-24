using InvoiceApi.Exceptions;

namespace InvoiceApi.Middleware;

/// <summary>
/// Maps exceptions to HTTP status codes with the { error } body shape the
/// frontend expects. Controllers throw; nobody try/catches per action.
/// Domain exceptions carry their own client-facing message; anything else is
/// logged and answered with a generic 500 — no exception text leaves the API.
/// </summary>
public class ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await next(ctx);
        }
        catch (Exception ex)
        {
            // Nothing left to answer: the response is already on the wire, or
            // the client went away and the cancellation is just that.
            if (ctx.Response.HasStarted
                || (ex is OperationCanceledException && ctx.RequestAborted.IsCancellationRequested))
                throw;

            if (StatusCodeFor(ex) is int status)
            {
                await ErrorResponses.WriteAsync(ctx, status, ex.Message, (ex as AppException)?.Code);
                return;
            }

            logger.LogError(ex, "Unhandled exception for {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
            await ErrorResponses.WriteAsync(
                ctx, StatusCodes.Status500InternalServerError, ErrorResponses.Unexpected);
        }
    }

    private static int? StatusCodeFor(Exception ex) => ex switch
    {
        ValidationException => StatusCodes.Status400BadRequest,
        UnauthorizedException => StatusCodes.Status401Unauthorized,
        ForbiddenException => StatusCodes.Status403Forbidden,
        NotFoundException => StatusCodes.Status404NotFound,
        ConflictException => StatusCodes.Status409Conflict,
        // Kestrel's request-level rejections, e.g. 413 once a body exceeds MaxRequestBodySize
        BadHttpRequestException bad => bad.StatusCode,
        _ => null
    };
}
