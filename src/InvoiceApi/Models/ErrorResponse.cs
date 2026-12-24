using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace InvoiceApi.Models;

/// <summary>
/// The one body every error response carries. <c>Error</c> is either a
/// human-readable sentence or — where a client has to branch on it — a stable
/// machine code (<c>email_not_verified</c>, <c>validation_failed</c>, …).
/// <c>Code</c> names the reason next to a sentence, for a client that shows its
/// own text; the field is absent where no code is defined.
/// </summary>
public record ErrorResponse(
    string Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code = null);

/// <summary>
/// Body of a 400 from model validation/binding: the common <c>error</c> field
/// (always <c>validation_failed</c>) plus the messages per offending field.
/// Keys are the names the client sent — camelCase JSON paths such as
/// <c>lineItems[0].quantity</c>, a query parameter name, or <c>$</c> for the
/// body as a whole.
/// </summary>
public record ValidationErrorResponse(
    [property: Required] string Error,
    [property: Required] IReadOnlyDictionary<string, string[]> Errors);
