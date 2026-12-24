using System.Text.Json.Serialization;
using InvoiceApi.Models;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.WebUtilities;

namespace InvoiceApi.Middleware;

/// <summary>
/// Everything that makes an error response look the same: <c>{ "error": "…" }</c>
/// as JSON, whichever part of the pipeline rejected the request. Wired up in
/// <c>Program.cs</c> via <see cref="AddApiControllers"/> and
/// <see cref="UseErrorResponses"/>; the rate limiter uses <see cref="WriteAsync"/>.
/// </summary>
public static class ErrorResponses
{
    /// <summary><c>error</c> value of every model-validation/binding 400.</summary>
    public const string ValidationFailed = "validation_failed";

    /// <summary>The only thing a client learns about an unhandled exception.</summary>
    public const string Unexpected = "An unexpected error occurred.";

    /// <summary>Key for errors that concern the request body as a whole.</summary>
    public const string BodyKey = "$";

    private const string InvalidInput = "The input was not valid.";
    private const string BodyRequired = "A non-empty request body is required.";

    /// <summary>
    /// Controllers with the API's JSON settings and error behaviour: validation
    /// failures answer with <see cref="ValidationErrorResponse"/> instead of
    /// problem details, and body-less error results (<c>Unauthorized()</c>, 415, …)
    /// are no longer turned into problem details either — they stay empty and
    /// get their <c>{ error }</c> body from <see cref="UseErrorResponses"/>.
    /// </summary>
    public static IMvcBuilder AddApiControllers(this IServiceCollection services) =>
        services.AddControllers()
            .AddJsonOptions(opts =>
            {
                opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                // Parser messages name CLR types and byte positions; the field path
                // (the key in "errors") is what the client needs.
                opts.AllowInputFormatterExceptionMessages = false;
            })
            .ConfigureApiBehaviorOptions(opts =>
            {
                opts.SuppressMapClientErrors = true;
                opts.InvalidModelStateResponseFactory = InvalidModelState;
            });

    /// <summary>
    /// Exception mapping plus a body for every error status that would otherwise
    /// leave the pipeline empty (401/403 from authentication, 404 for unknown
    /// routes, 405, 415, …). Must sit before routing, CORS and authentication.
    /// </summary>
    public static IApplicationBuilder UseErrorResponses(this IApplicationBuilder app)
    {
        app.UseMiddleware<ExceptionHandlingMiddleware>();
        // Only fires for 400–599 responses without a body and content type,
        // so hand-written error bodies and file downloads pass untouched.
        app.UseStatusCodePages(WriteStatusCodeBodyAsync);
        return app;
    }

    public static Task WriteStatusCodeBodyAsync(StatusCodeContext ctx)
    {
        var status = ctx.HttpContext.Response.StatusCode;
        return WriteAsync(ctx.HttpContext, status, MessageFor(status));
    }

    public static Task WriteAsync(
        HttpContext ctx, int status, string message, string? code = null, CancellationToken ct = default)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new ErrorResponse(message, code), ct);
    }

    /// <summary>Generic sentence for a status code that arrives without its own message.</summary>
    public static string MessageFor(int status) => status switch
    {
        StatusCodes.Status400BadRequest => "Bad request.",
        StatusCodes.Status401Unauthorized => "Unauthorized.",
        StatusCodes.Status403Forbidden => "Forbidden.",
        StatusCodes.Status404NotFound => "Not found.",
        StatusCodes.Status405MethodNotAllowed => "Method not allowed.",
        StatusCodes.Status413PayloadTooLarge => "Request body too large.",
        StatusCodes.Status415UnsupportedMediaType => "Unsupported media type.",
        StatusCodes.Status429TooManyRequests => "Too many requests.",
        StatusCodes.Status500InternalServerError => Unexpected,
        StatusCodes.Status503ServiceUnavailable => "Service unavailable.",
        _ => ReasonPhrases.GetReasonPhrase(status) is { Length: > 0 } phrase ? phrase + "." : "Request failed."
    };

    private static IActionResult InvalidModelState(ActionContext ctx)
    {
        var bodyParameters = ctx.ActionDescriptor.Parameters
            .Where(p => p.BindingInfo?.BindingSource == BindingSource.Body)
            .Select(p => p.Name)
            .ToArray();

        return new BadRequestObjectResult(FromModelState(ctx.ModelState, bodyParameters));
    }

    /// <summary>
    /// Model state → response body. <paramref name="bodyParameterNames"/> are the
    /// action's <c>[FromBody]</c> parameter names: MVC reports a missing or
    /// unreadable body under that C# name ("The dto field is required."), which
    /// means nothing to a client — it is reported under <c>$</c> instead, and only
    /// when nothing more specific was recorded.
    /// </summary>
    public static ValidationErrorResponse FromModelState(
        ModelStateDictionary modelState, IReadOnlyCollection<string> bodyParameterNames)
    {
        var errors = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        var bodyParameterFailed = false;

        foreach (var (key, entry) in modelState)
        {
            if (entry is null || entry.Errors.Count == 0)
                continue;

            if (bodyParameterNames.Contains(key))
            {
                bodyParameterFailed = true;
                continue;
            }

            var field = FieldName(key);
            if (!errors.TryGetValue(field, out var messages))
                errors[field] = messages = [];

            foreach (var error in entry.Errors)
            {
                // Empty when the error only carries an exception (unreadable JSON)
                var message = string.IsNullOrEmpty(error.ErrorMessage) ? InvalidInput : error.ErrorMessage;
                if (!messages.Contains(message))
                    messages.Add(message);
            }
        }

        if (bodyParameterFailed && errors.Count == 0)
            errors[BodyKey] = [BodyRequired];

        return new ValidationErrorResponse(
            ValidationFailed,
            errors.ToDictionary(e => e.Key, e => e.Value.ToArray(), StringComparer.Ordinal));
    }

    /// <summary>
    /// Model-state key → the name the client sent. Validation attributes report
    /// C# names (<c>LineItems[0].Description</c>), the JSON reader reports JSON
    /// paths (<c>$.lineItems[0].description</c>); both become
    /// <c>lineItems[0].description</c>. The body as a whole is <c>$</c>.
    /// </summary>
    public static string FieldName(string modelStateKey)
    {
        var path = modelStateKey;
        if (path.StartsWith("$.", StringComparison.Ordinal))
            path = path[2..];

        if (path.Length == 0 || path == BodyKey)
            return BodyKey;

        var segments = path.Split('.');
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length > 0 && char.IsUpper(segments[i][0]))
                segments[i] = char.ToLowerInvariant(segments[i][0]) + segments[i][1..];
        }

        return string.Join('.', segments);
    }
}
