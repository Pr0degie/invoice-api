using FluentAssertions;
using InvoiceApi.Middleware;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace InvoiceApi.Tests;

// The pure part of the uniform error shape: model state → { error, errors } and
// the names a client sees. What MVC actually puts into the model state is
// covered by ErrorShapePipelineTests.
public class ErrorResponsesTests
{
    [Theory]
    [InlineData("Email", "email")]
    [InlineData("LineItems[0].Description", "lineItems[0].description")]
    [InlineData("$.lineItems[0].quantity", "lineItems[0].quantity")]
    [InlineData("$.status", "status")]
    [InlineData("page", "page")]
    [InlineData("$", "$")]
    [InlineData("", "$")]
    public void FieldName_IsTheNameTheClientSent(string modelStateKey, string expected)
    {
        ErrorResponses.FieldName(modelStateKey).Should().Be(expected);
    }

    [Fact]
    public void FromModelState_ReportsEachFieldUnderItsJsonName()
    {
        var modelState = new ModelStateDictionary();
        modelState.AddModelError("Email", "The Email field is required.");
        modelState.AddModelError("LineItems[0].Quantity", "Out of range.");
        modelState.AddModelError("LineItems[0].Quantity", "Out of range.");

        var body = ErrorResponses.FromModelState(modelState, ["dto"]);

        body.Error.Should().Be("validation_failed");
        body.Errors.Keys.Should().BeEquivalentTo("email", "lineItems[0].quantity");
        body.Errors["email"].Should().Equal("The Email field is required.");
        body.Errors["lineItems[0].quantity"].Should().Equal("Out of range.");
    }

    [Fact]
    public void FromModelState_ErrorWithoutMessage_GetsAGenericOne()
    {
        // Unreadable JSON arrives as an exception without a message for the client
        var modelState = new ModelStateDictionary();
        modelState.TryAddModelException("$.taxRate", new InvalidOperationException("System.Decimal at byte 12"));

        var body = ErrorResponses.FromModelState(modelState, ["request"]);

        body.Errors.Should().ContainKey("taxRate")
            .WhoseValue.Should().Equal("The input was not valid.");
    }

    [Fact]
    public void FromModelState_MissingBody_IsReportedOnceUnderTheBodyKey()
    {
        var modelState = new ModelStateDictionary();
        modelState.AddModelError("", "A non-empty request body is required.");
        modelState.AddModelError("dto", "The dto field is required.");

        var body = ErrorResponses.FromModelState(modelState, ["dto"]);

        body.Errors.Keys.Should().Equal("$");
        body.Errors["$"].Should().Equal("A non-empty request body is required.");
    }

    [Fact]
    public void FromModelState_OnlyTheBodyParameterFailed_StillNamesNoCSharpParameter()
    {
        var modelState = new ModelStateDictionary();
        modelState.AddModelError("dto", "The dto field is required.");

        var body = ErrorResponses.FromModelState(modelState, ["dto"]);

        body.Errors.Keys.Should().Equal("$");
        body.Errors["$"].Should().Equal("A non-empty request body is required.");
    }

    [Theory]
    [InlineData(401, "Unauthorized.")]
    [InlineData(403, "Forbidden.")]
    [InlineData(404, "Not found.")]
    [InlineData(405, "Method not allowed.")]
    [InlineData(415, "Unsupported media type.")]
    [InlineData(429, "Too many requests.")]
    [InlineData(500, "An unexpected error occurred.")]
    [InlineData(503, "Service unavailable.")]
    [InlineData(406, "Not Acceptable.")]
    [InlineData(599, "Request failed.")]
    public void MessageFor_HasASentenceForEveryStatus(int status, string expected)
    {
        ErrorResponses.MessageFor(status).Should().Be(expected);
    }
}
