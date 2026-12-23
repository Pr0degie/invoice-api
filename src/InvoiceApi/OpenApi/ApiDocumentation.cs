using System.ComponentModel.DataAnnotations;
using System.Reflection;
using InvoiceApi.Models;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace InvoiceApi.OpenApi;

/// <summary>
/// The swagger document. The frontend generates its types from it, so what
/// Swashbuckle does not see by itself is added here.
/// </summary>
public static class ApiDocumentation
{
    public static IServiceCollection AddApiDocumentation(this IServiceCollection services) =>
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo { Title = "InvoiceApi", Version = "v1" });
            c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Name = "Authorization",
                Type = SecuritySchemeType.Http,
                Scheme = "Bearer",
                BearerFormat = "JWT",
                In = ParameterLocation.Header,
                Description = "Enter your JWT access token"
            });
            c.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme
                    {
                        Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
                    },
                    Array.Empty<string>()
                }
            });
            c.SchemaFilter<RecordConstraintsFilter>();
            c.OperationFilter<ValidationErrorFilter>();
        });
}

/// <summary>
/// Validation attributes of positional records. MVC wants them on the constructor
/// parameter, Swashbuckle only reads them from the property — without this the auth
/// bodies appear with every field optional and unlimited.
/// </summary>
public class RecordConstraintsFilter : ISchemaFilter
{
    public void Apply(OpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema.Properties.Count == 0 || context.Type.GetConstructors() is not [var constructor])
            return;

        foreach (var parameter in constructor.GetParameters())
        {
            var (name, property) = schema.Properties.FirstOrDefault(
                p => p.Key.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (property is null)
                continue;

            if (parameter.GetCustomAttribute<RequiredAttribute>() is not null)
            {
                schema.Required.Add(name);
                property.Nullable = false;
                property.MinLength ??= property.Type == "string" ? 1 : null; // [Required] refuses ""
            }
            if (parameter.GetCustomAttribute<MinLengthAttribute>() is { } min)
                property.MinLength = min.Length;
            if (parameter.GetCustomAttribute<MaxLengthAttribute>() is { } max)
                property.MaxLength = max.Length;
            if (parameter.GetCustomAttribute<EmailAddressAttribute>() is not null)
                property.Format = "email";
        }
    }
}

/// <summary>
/// The <c>validation_failed</c> 400 of every operation that binds a body or query
/// parameters (see ErrorResponses). Where the action declares a 400 of its own,
/// both bodies are possible.
/// </summary>
public class ValidationErrorFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var bindsInput = operation.RequestBody is not null
            || context.ApiDescription.ParameterDescriptions.Any(p => p.Source == BindingSource.Query);
        if (!bindsInput)
            return;

        var validationError = context.SchemaGenerator.GenerateSchema(
            typeof(ValidationErrorResponse), context.SchemaRepository);

        if (!operation.Responses.TryGetValue("400", out var response))
        {
            operation.Responses.Add("400", new OpenApiResponse
            {
                Description = "Bad Request",
                Content = { ["application/json"] = new OpenApiMediaType { Schema = validationError } }
            });
            return;
        }

        foreach (var content in response.Content.Values)
            content.Schema = new OpenApiSchema { OneOf = [content.Schema, validationError] };
    }
}
