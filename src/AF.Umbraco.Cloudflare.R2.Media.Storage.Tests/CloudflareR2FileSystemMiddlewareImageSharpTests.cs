using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Middlewares;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp.Web;
using SixLabors.ImageSharp.Web.Commands;
using SixLabors.ImageSharp.Web.DependencyInjection;
using SixLabors.ImageSharp.Web.Middleware;
using SixLabors.ImageSharp.Web.Processors;
using System.Globalization;
using System.Net;
using Umbraco.Cms.Core.Hosting;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies that R2 media delivery routes only recognized commands to ImageSharp.
/// </summary>
public sealed class CloudflareR2FileSystemMiddlewareImageSharpTests
{
    private static readonly byte[] PngContent = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Verifies that a recognized ImageSharp command combined with unrelated parameters continues through the pipeline without accessing R2.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_ImageSharpCommand_ContinuesToNextMiddleware()
    {
        using ServiceProvider imageSharpServices = CreateImageSharpServices();
        using var s3Client = new ImageSharpAmazonS3Client();
        CloudflareR2FileSystemMiddleware middleware = CreateMiddleware(s3Client, imageSharpServices);
        DefaultHttpContext context = CreateMediaContext("?width=320&v=1dcce71ae06a690");
        bool nextInvoked = false;

        await middleware.InvokeAsync(context, _ =>
        {
            nextInvoked = true;
            return Task.CompletedTask;
        });

        Assert.True(nextInvoked);
        Assert.Equal(0, s3Client.MetadataRequestCount);
    }

    /// <summary>
    /// Verifies that an unrelated parameter does not prevent complete delivery of the original media from R2.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_UnknownQueryParameter_ServesOriginalMediaFromR2()
    {
        using ServiceProvider imageSharpServices = CreateImageSharpServices();
        using var s3Client = new ImageSharpAmazonS3Client(PngContent, "image/png");
        CloudflareR2FileSystemMiddleware middleware = CreateMiddleware(s3Client, imageSharpServices);
        DefaultHttpContext context = CreateMediaContext("?v=1dcce71ae06a690");
        bool nextInvoked = false;

        await middleware.InvokeAsync(context, _ =>
        {
            nextInvoked = true;
            return Task.CompletedTask;
        });

        Assert.False(nextInvoked);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("image/png", context.Response.ContentType);
        Assert.Equal(PngContent.Length, context.Response.ContentLength);
        Assert.Equal(PngContent, ((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(1, s3Client.MetadataRequestCount);
        Assert.Equal(1, s3Client.ObjectRequestCount);
        Assert.Equal("media/example.png", s3Client.LastMetadataRequestKey);
        Assert.Equal("media/example.png", s3Client.LastObjectRequestKey);
    }

    /// <summary>
    /// Verifies that standard dependency-injection activation selects the constructor with injected ImageSharp filtering.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_DependencyInjection_InjectsRequestFiltering()
    {
        using var s3Client = new ImageSharpAmazonS3Client();
        var services = new ServiceCollection();
        services.AddImageSharp();
        services.AddSingleton<IOptionsMonitor<CloudflareR2FileSystemOptions>>(CreateOptionsMonitor());
        services.AddSingleton<IHostingEnvironment, TestUmbracoHostingEnvironment>();
        services.AddKeyedSingleton<IAmazonS3>(CloudflareR2ClientFactory.ServiceKey, s3Client);

        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        using ServiceProvider emptyRequestServices = new ServiceCollection().BuildServiceProvider();
        CloudflareR2FileSystemMiddleware middleware = ActivatorUtilities.CreateInstance<CloudflareR2FileSystemMiddleware>(serviceProvider);
        DefaultHttpContext context = CreateMediaContext("?v=1dcce71ae06a690");
        context.RequestServices = emptyRequestServices;
        bool nextInvoked = false;

        await middleware.InvokeAsync(context, _ =>
        {
            nextInvoked = true;
            return Task.CompletedTask;
        });

        Assert.Equal(1, s3Client.MetadataRequestCount);
        Assert.True(nextInvoked);
    }

    /// <summary>
    /// Verifies that commands declared by custom processors are routed to ImageSharp.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_CustomProcessorCommand_ContinuesToNextMiddleware()
    {
        using ServiceProvider imageSharpServices = CreateImageSharpServices(includeCustomProcessor: true);
        using var s3Client = new ImageSharpAmazonS3Client();
        CloudflareR2FileSystemMiddleware middleware = CreateMiddleware(s3Client, imageSharpServices);
        DefaultHttpContext context = CreateMediaContext("?custom=enabled&v=1dcce71ae06a690");
        bool nextInvoked = false;

        await middleware.InvokeAsync(context, _ =>
        {
            nextInvoked = true;
            return Task.CompletedTask;
        });

        Assert.True(nextInvoked);
        Assert.Equal(0, s3Client.MetadataRequestCount);
    }

    /// <summary>
    /// Verifies that ImageSharp remains solely responsible for the parsing callback and that it is not invoked twice.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_UnknownQueryParameter_DoesNotInvokeImageSharpParseCallback()
    {
        int callbackInvocations = 0;
        using ServiceProvider imageSharpServices = CreateImageSharpServices(
            options => options.OnParseCommandsAsync = _ =>
            {
                callbackInvocations++;
                return Task.CompletedTask;
            });
        using var s3Client = new ImageSharpAmazonS3Client();
        CloudflareR2FileSystemMiddleware middleware = CreateMiddleware(s3Client, imageSharpServices);
        DefaultHttpContext context = CreateMediaContext("?v=1dcce71ae06a690");

        await middleware.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(0, callbackInvocations);
        Assert.Equal(1, s3Client.MetadataRequestCount);
    }

    /// <summary>
    /// Verifies that requests outside the media path continue unchanged without accessing R2.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_NonMediaPath_ContinuesToNextMiddleware()
    {
        using ServiceProvider imageSharpServices = CreateImageSharpServices();
        using var s3Client = new ImageSharpAmazonS3Client();
        CloudflareR2FileSystemMiddleware middleware = CreateMiddleware(s3Client, imageSharpServices);
        var context = new DefaultHttpContext();
        context.Request.Path = "/health";
        bool nextInvoked = false;

        await middleware.InvokeAsync(context, _ =>
        {
            nextInvoked = true;
            return Task.CompletedTask;
        });

        Assert.True(nextInvoked);
        Assert.Equal(0, s3Client.MetadataRequestCount);
    }

    private static DefaultHttpContext CreateMediaContext(string queryString)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/media/example.png";
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static ServiceProvider CreateImageSharpServices(
        Action<ImageSharpMiddlewareOptions>? configure = null,
        bool includeCustomProcessor = false)
    {
        var services = new ServiceCollection();
        IImageSharpBuilder builder = services.AddImageSharp(configure ?? (_ => { }));

        if (includeCustomProcessor)
        {
            builder.AddProcessor<CustomImageWebProcessor>();
        }

        return services.BuildServiceProvider();
    }

    private static CloudflareR2FileSystemMiddleware CreateMiddleware(IAmazonS3 s3Client, IServiceProvider imageSharpServices) =>
        new(
            CreateOptionsMonitor(),
            new TestUmbracoHostingEnvironment(),
            s3Client,
            imageSharpServices.GetRequiredService<IRequestParser>(),
            imageSharpServices.GetRequiredService<RequestAuthorizationUtilities>());

    private static TestOptionsMonitor CreateOptionsMonitor() => new(R2TestInfrastructure.CreateOptions());

    private sealed class ImageSharpAmazonS3Client(byte[]? content = null, string contentType = "application/octet-stream") : AmazonS3Client(
        new AnonymousAWSCredentials(),
        RegionEndpoint.USEast1)
    {
        public int MetadataRequestCount { get; private set; }

        public int ObjectRequestCount { get; private set; }

        public string? LastMetadataRequestKey { get; private set; }

        public string? LastObjectRequestKey { get; private set; }

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            GetObjectMetadataRequest request,
            CancellationToken cancellationToken = default)
        {
            MetadataRequestCount++;
            LastMetadataRequestKey = request.Key;

            if (content is null)
            {
                return Task.FromException<GetObjectMetadataResponse>(new AmazonS3Exception("Not found")
                {
                    StatusCode = HttpStatusCode.NotFound
                });
            }

            var response = new GetObjectMetadataResponse
            {
                ContentLength = content.Length,
                ETag = "\"test-etag\"",
                LastModified = new DateTime(2026, 9, 7, 0, 0, 0, DateTimeKind.Utc)
            };
            response.Headers.ContentType = contentType;
            return Task.FromResult(response);
        }

        public override Task<GetObjectResponse> GetObjectAsync(
            GetObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            ObjectRequestCount++;
            LastObjectRequestKey = request.Key;

            return Task.FromResult(new GetObjectResponse
            {
                ResponseStream = new MemoryStream(content ?? [], writable: false)
            });
        }
    }

    private sealed class CustomImageWebProcessor : IImageWebProcessor
    {
        public IEnumerable<string> Commands { get; } = ["custom"];

        public FormattedImage Process(
            FormattedImage image,
            ILogger logger,
            CommandCollection commands,
            CommandParser parser,
            CultureInfo culture) => image;

        public bool RequiresTrueColorPixelFormat(
            CommandCollection commands,
            CommandParser parser,
            CultureInfo culture) => false;
    }
}
