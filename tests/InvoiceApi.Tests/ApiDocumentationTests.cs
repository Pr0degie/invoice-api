using FluentAssertions;
using InvoiceApi.Controllers;
using InvoiceApi.Middleware;
using InvoiceApi.OpenApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.Swagger;

namespace InvoiceApi.Tests;

// The frontend generates its types from this document, so a gap in it is a gap
// in the frontend's type check.
public class ApiDocumentationTests
{
    private readonly OpenApiDocument _doc;

    public ApiDocumentationTests()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddApiControllers().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            parts.ApplicationParts.Add(new AssemblyPart(typeof(AuthController).Assembly));
        });
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddApiDocumentation();
        var app = builder.Build();
        app.MapControllers();

        _doc = app.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
    }

    [Fact]
    public void AuthBodies_CarryTheirConstraints()
    {
        var register = _doc.Components.Schemas["RegisterDto"];

        register.Required.Should().BeEquivalentTo("email", "password", "name");
        register.Properties["email"].Should().Match<OpenApiSchema>(
            p => p.MaxLength == 256 && p.Format == "email" && !p.Nullable);
        register.Properties["password"].Should().Match<OpenApiSchema>(p => p.MinLength == 8 && p.MaxLength == 128);
        register.Properties["locale"].Should().Match<OpenApiSchema>(p => p.MaxLength == 10 && p.Nullable);

        _doc.Components.Schemas["LoginDto"].Required.Should().BeEquivalentTo("email", "password");
        _doc.Components.Schemas["UpdateProfileDto"].Required.Should().BeEmpty();
    }

    [Fact]
    public void ValidationErrors_AreTypedWhereInputIsBound()
    {
        _doc.Components.Schemas["ValidationErrorResponse"].Required.Should().BeEquivalentTo("error", "errors");

        // No 400 of its own → only the validation body
        BadRequest("/api/auth/login", OperationType.Post).Reference.Id.Should().Be("ValidationErrorResponse");
        // Service-level 400 as well → either body
        BadRequest("/api/invoices/{id}/finalize", OperationType.Post).OneOf.Select(s => s.Reference.Id)
            .Should().Equal("ErrorResponse", "ValidationErrorResponse");
        // Nothing to bind
        BadRequest("/api/invoices/{id}/reopen", OperationType.Post).Reference.Id.Should().Be("ErrorResponse");
    }

    private OpenApiSchema BadRequest(string path, OperationType method) =>
        _doc.Paths[path].Operations[method].Responses["400"].Content["application/json"].Schema;
}
