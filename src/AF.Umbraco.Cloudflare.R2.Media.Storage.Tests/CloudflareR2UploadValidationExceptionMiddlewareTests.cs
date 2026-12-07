using AF.Umbraco.Cloudflare.R2.Media.Storage.Middlewares;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using System.Globalization;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies the upload pre-validation and the culture scope of the upload validation middleware.
/// </summary>
public sealed class CloudflareR2UploadValidationExceptionMiddlewareTests
{
    /// <summary>
    /// Verifies that an invalid image uploaded to the temporary-file endpoint is rejected before reaching Umbraco.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_InvalidImageOnTemporaryFileUpload_ReturnsBadRequest()
    {
        DefaultHttpContext context = CreateUploadContext(
            CloudflareR2UploadValidationExceptionMiddleware.TemporaryFileUploadPath, "broken.jpg", "image/jpeg", [1, 2, 3, 4]);
        bool nextCalled = false;

        await CreateMiddleware().InvokeAsync(context, _ => { nextCalled = true; return Task.CompletedTask; });

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
    }

    /// <summary>
    /// Verifies that a valid image uploaded to the temporary-file endpoint reaches Umbraco.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_ValidImageOnTemporaryFileUpload_CallsNext()
    {
        byte[] png = new byte[64];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        DefaultHttpContext context = CreateUploadContext(
            CloudflareR2UploadValidationExceptionMiddleware.TemporaryFileUploadPath, "photo.png", "image/png", png);
        bool nextCalled = false;

        await CreateMiddleware().InvokeAsync(context, _ => { nextCalled = true; return Task.CompletedTask; });

        Assert.True(nextCalled);
    }

    /// <summary>
    /// Verifies that form posts to other endpoints are not pre-validated.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_InvalidImageOnOtherEndpoint_CallsNext()
    {
        DefaultHttpContext context = CreateUploadContext("/umbraco/management/api/v1/media", "broken.jpg", "image/jpeg", [1, 2, 3, 4]);
        bool nextCalled = false;

        await CreateMiddleware().InvokeAsync(context, _ => { nextCalled = true; return Task.CompletedTask; });

        Assert.True(nextCalled);
    }

    /// <summary>
    /// Verifies that the request culture is applied to Management API requests and restored afterwards.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_ManagementApiRequest_AppliesRequestCulture()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        var context = new DefaultHttpContext();
        context.Request.Path = "/umbraco/management/api/v1/media";
        context.Request.Headers.AcceptLanguage = "it-IT";
        string? cultureInNext = null;

        await CreateMiddleware().InvokeAsync(context, _ => { cultureInNext = CultureInfo.CurrentCulture.Name; return Task.CompletedTask; });

        Assert.Equal("it-IT", cultureInNext);
        Assert.Equal(original, CultureInfo.CurrentCulture);
    }

    /// <summary>
    /// Verifies that the thread culture is left untouched for every request outside the Management API.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_SiteRequest_KeepsThreadCulture()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        var context = new DefaultHttpContext();
        context.Request.Path = "/products";
        context.Request.Headers.AcceptLanguage = original.Name == "it-IT" ? "de-DE" : "it-IT";
        string? cultureInNext = null;

        await CreateMiddleware().InvokeAsync(context, _ => { cultureInNext = CultureInfo.CurrentCulture.Name; return Task.CompletedTask; });

        Assert.Equal(original.Name, cultureInNext);
    }

    private static CloudflareR2UploadValidationExceptionMiddleware CreateMiddleware() =>
        new(NullLogger<CloudflareR2UploadValidationExceptionMiddleware>.Instance);

    private static DefaultHttpContext CreateUploadContext(string path, string fileName, string contentType, byte[] content)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.ContentType = "multipart/form-data; boundary=test";
        context.Response.Body = new MemoryStream();

        var file = new FormFile(new MemoryStream(content), 0, content.Length, "File", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
        context.Request.Form = new FormCollection(
            new Dictionary<string, StringValues> { ["Id"] = Guid.NewGuid().ToString() },
            new FormFileCollection { file });

        return context;
    }
}
