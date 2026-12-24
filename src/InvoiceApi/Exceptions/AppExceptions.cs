namespace InvoiceApi.Exceptions;

/// <summary>
/// A refusal the client is told about. The message is an English sentence (or one of
/// the older codes the frontend matches in <c>error</c>); <paramref name="code"/>
/// additionally names the reason for a client that shows its own text.
/// </summary>
public abstract class AppException(string message, string? code = null) : Exception(message)
{
    public string? Code { get; } = code;
}

public class NotFoundException(string message) : AppException(message);
public class ValidationException(string message, string? code = null) : AppException(message, code);
public class UnauthorizedException(string message) : AppException(message);
public class ForbiddenException(string message) : AppException(message);
public class ConflictException(string message, string? code = null) : AppException(message, code);
