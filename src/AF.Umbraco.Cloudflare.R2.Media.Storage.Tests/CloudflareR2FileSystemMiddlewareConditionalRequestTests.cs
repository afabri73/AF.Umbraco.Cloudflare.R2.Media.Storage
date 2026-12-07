using AF.Umbraco.Cloudflare.R2.Media.Storage.Middlewares;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using SixLabors.ImageSharp.Web;
using SixLabors.ImageSharp.Web.Commands;
using SixLabors.ImageSharp.Web.DependencyInjection;
using System.Net;
using System.Text;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies conditional and range request handling of the R2 media delivery middleware.
/// </summary>
public sealed class CloudflareR2FileSystemMiddlewareConditionalRequestTests
{
    private const string CurrentETag = "\"current-etag\"";
    private const string ObjectContentType = "video/mp4";
    private static readonly DateTime LastModified = new(2026, 9, 7, 10, 30, 15, DateTimeKind.Utc);
    private static readonly byte[] Content = [.. Enumerable.Range(0, 100).Select(i => (byte)i)];

    /// <summary>
    /// Verifies that the R2 object response is disposed after a complete delivery, releasing its HTTP connection.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_CompleteDelivery_DisposesR2ObjectResponse()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(Content, ((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(1, s3Client.ObjectRequestCount);
        Assert.Equal(1, s3Client.DisposedResponseStreamCount);
        Assert.Equal(0L, s3Client.LastRequestedRange?.Start);
        Assert.Equal(Content.Length - 1L, s3Client.LastRequestedRange?.End);
    }

    /// <summary>
    /// Verifies that the R2 object response is disposed after a partial delivery.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_RangeDelivery_DisposesR2ObjectResponse()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = "bytes=10-19";

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status206PartialContent, context.Response.StatusCode);
        Assert.Equal(Content[10..20], ((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(1, s3Client.DisposedResponseStreamCount);
    }

    /// <summary>
    /// Verifies that malformed date validators are ignored instead of producing an HTTP 500.
    /// </summary>
    /// <param name="headerName">The conditional header under test.</param>
    /// <param name="withRange">Whether the request also sends a <c>Range</c> header.</param>
    [Theory]
    [InlineData("If-Modified-Since", false)]
    [InlineData("If-Unmodified-Since", true)]
    public async Task InvokeAsync_MalformedConditionalDate_IsIgnored(string headerName, bool withRange)
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers[headerName] = "not-a-date";
        if (withRange)
        {
            context.Request.Headers.Range = "bytes=0-9";
        }

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(withRange ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.False(IsConditionDateSet(s3Client.LastMetadataRequest!.ModifiedSinceDate));
        Assert.False(IsConditionDateSet(s3Client.LastMetadataRequest.UnmodifiedSinceDate));
    }

    /// <summary>
    /// Verifies that a valid <c>If-Modified-Since</c> date is forwarded to R2 in UTC.
    /// </summary>
    [Fact]
    public void GetAccessCondition_ValidIfModifiedSince_ForwardsUtcDate()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.IfModifiedSince = "Mon, 07 Sep 2026 10:30:15 GMT";

        GetObjectMetadataRequest request = CloudflareR2FileSystemMiddleware.GetAccessCondition(context.Request, "media/example.png", "test-bucket");

        Assert.Equal(LastModified, request.ModifiedSinceDate);
        Assert.Equal(DateTimeKind.Utc, request.ModifiedSinceDate!.Value.Kind);
    }

    /// <summary>
    /// Verifies that a failed <c>If-Unmodified-Since</c> precondition returns HTTP 412 without retrying R2.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_IfUnmodifiedSinceNotMet_ReturnsPreconditionFailed()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = "bytes=0-9";
        context.Request.Headers.IfUnmodifiedSince = "Mon, 07 Sep 2026 10:00:00 GMT";

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status412PreconditionFailed, context.Response.StatusCode);
        Assert.Equal(1, s3Client.MetadataRequestCount);
        Assert.Equal(0, s3Client.ObjectRequestCount);
    }

    /// <summary>
    /// Verifies that the requested range is served when the <c>If-Range</c> validator matches the current object.
    /// </summary>
    /// <param name="ifRange">An <c>If-Range</c> value that matches the current object.</param>
    [Theory]
    [InlineData(CurrentETag)]
    [InlineData("Mon, 07 Sep 2026 10:30:15 GMT")]
    public async Task InvokeAsync_IfRangeMatches_ServesRange(string ifRange)
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = "bytes=10-19";
        context.Request.Headers.IfRange = ifRange;

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status206PartialContent, context.Response.StatusCode);
        Assert.Equal(Content[10..20], ((MemoryStream)context.Response.Body).ToArray());
    }

    /// <summary>
    /// Verifies that the complete current object is served when the <c>If-Range</c> validator does not match.
    /// </summary>
    /// <param name="ifRange">An <c>If-Range</c> value that does not match the current object.</param>
    [Theory]
    [InlineData("\"previous-etag\"")]
    [InlineData("W/\"current-etag\"")]
    [InlineData("Mon, 07 Sep 2026 09:00:00 GMT")]
    public async Task InvokeAsync_IfRangeDoesNotMatch_ServesCompleteObject(string ifRange)
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = "bytes=10-19";
        context.Request.Headers.IfRange = ifRange;

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(Content.Length, context.Response.ContentLength);
        Assert.False(context.Response.Headers.ContainsKey("Content-Range"));
        Assert.Equal(Content, ((MemoryStream)context.Response.Body).ToArray());
    }

    /// <summary>
    /// Verifies that a single-range response carries the content type of the object, as required by RFC 9110.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_SingleRange_UsesObjectContentType()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = "bytes=10-19";

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status206PartialContent, context.Response.StatusCode);
        Assert.Equal(ObjectContentType, context.Response.ContentType);
    }

    /// <summary>
    /// Verifies that a range ending at the first byte downloads that byte only.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_FirstByteRange_ServesOneByte()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = "bytes=0-0";

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status206PartialContent, context.Response.StatusCode);
        Assert.Equal(Content[0..1], ((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(0L, s3Client.LastRequestedRange?.End);
    }

    /// <summary>
    /// Verifies the RFC 9110 multipart/byteranges layout: CRLF line endings, per-part headers and closing boundary.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_MultipleRanges_WritesCrLfDelimitedMultipart()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = "bytes=0-1,5-6";

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status206PartialContent, context.Response.StatusCode);
        string contentType = context.Response.ContentType!;
        Assert.StartsWith("multipart/byteranges; boundary=", contentType, StringComparison.Ordinal);
        string boundary = contentType["multipart/byteranges; boundary=".Length..];

        string expected =
            $"--{boundary}\r\nContent-Type: {ObjectContentType}\r\nContent-Range: bytes 0-1/100\r\n\r\n\u0000\u0001\r\n"
            + $"--{boundary}\r\nContent-Type: {ObjectContentType}\r\nContent-Range: bytes 5-6/100\r\n\r\n\u0005\u0006\r\n"
            + $"--{boundary}--\r\n";
        Assert.Equal(expected, Encoding.Latin1.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    /// <summary>
    /// Verifies that the <c>Cache-Control</c> max-age follows the configured value, with a seven-day default.
    /// </summary>
    /// <param name="configuredSeconds">The configured max-age, or null to keep the default.</param>
    /// <param name="expectedSeconds">The expected max-age in the response.</param>
    [Theory]
    [InlineData(null, 604800)]
    [InlineData(3600, 3600)]
    public async Task InvokeAsync_CompleteDelivery_UsesConfiguredMaxAge(int? configuredSeconds, int expectedSeconds)
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        var options = new CloudflareR2FileSystemOptions { BucketName = "test-bucket", VirtualPath = "~/media" };
        if (configuredSeconds.HasValue)
        {
            options.CacheControlMaxAgeSeconds = configuredSeconds.Value;
        }

        await CreateMiddleware(s3Client, services, options).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), context.Response.GetTypedHeaders().CacheControl?.MaxAge);
    }

    /// <summary>
    /// Verifies the RFC 9110 handling of single ranges at and beyond the end of the object.
    /// </summary>
    /// <param name="range">The <c>Range</c> header.</param>
    /// <param name="expectedStart">The first byte served.</param>
    /// <param name="expectedEnd">The last byte served.</param>
    [Theory]
    [InlineData("bytes=-500", 0, 99)]
    [InlineData("bytes=-10", 90, 99)]
    [InlineData("bytes=90-500", 90, 99)]
    [InlineData("bytes=95-", 95, 99)]
    [InlineData("bytes=200-300,0-1", 0, 1)]
    public async Task InvokeAsync_SatisfiableRange_ServesClampedRange(string range, int expectedStart, int expectedEnd)
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = range;

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status206PartialContent, context.Response.StatusCode);
        Assert.Equal($"bytes {expectedStart}-{expectedEnd}/100", context.Response.Headers.ContentRange.ToString());
        Assert.Equal(Content[expectedStart..(expectedEnd + 1)], ((MemoryStream)context.Response.Body).ToArray());
    }

    /// <summary>
    /// Verifies that a range set with no satisfiable range returns HTTP 416 with the object length and no body.
    /// </summary>
    /// <param name="range">The <c>Range</c> header.</param>
    [Theory]
    [InlineData("bytes=100-")]
    [InlineData("bytes=150-200")]
    [InlineData("bytes=100-150,300-400")]
    public async Task InvokeAsync_UnsatisfiableRange_ReturnsRangeNotSatisfiable(string range)
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = range;

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status416RangeNotSatisfiable, context.Response.StatusCode);
        Assert.Equal("bytes */100", context.Response.Headers.ContentRange.ToString());
        Assert.Empty(((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal(0, s3Client.ObjectRequestCount);
    }

    /// <summary>
    /// Verifies that a <c>Range</c> header with a unit other than bytes is ignored and the complete object is served.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_NonByteRangeUnit_ServesCompleteObject()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.Range = "items=0-1";

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(Content, ((MemoryStream)context.Response.Body).ToArray());
    }

    /// <summary>
    /// Verifies that an empty object has no satisfiable range.
    /// </summary>
    [Fact]
    public void ResolveRanges_EmptyObject_ReturnsNoRange()
    {
        var ranges = new List<RangeItemHeaderValue> { new(0, 10), new(null, 5) };

        Assert.Empty(CloudflareR2FileSystemMiddleware.ResolveRanges(ranges, 0));
    }

    /// <summary>
    /// Verifies that a suffix range of zero bytes is unsatisfiable and does not hide the other ranges.
    /// </summary>
    [Fact]
    public void ResolveRanges_ZeroSuffix_IsOmitted()
    {
        var ranges = new List<RangeItemHeaderValue> { new(null, 0), new(5, 6) };

        ByteRange range = Assert.Single(CloudflareR2FileSystemMiddleware.ResolveRanges(ranges, 100));

        Assert.Equal(5L, range.Start);
        Assert.Equal(6L, range.End);
    }

    /// <summary>
    /// Verifies that conditional failures are recognized from the HTTP status or the S3 error code, also when wrapped.
    /// </summary>
    [Fact]
    public void TryGetConditionalStatusCode_RecognizesStatusAndErrorCode()
    {
        var notModified = new AmazonS3Exception("any text") { StatusCode = HttpStatusCode.NotModified };
        var preconditionByCode = new AmazonS3Exception("any text") { StatusCode = HttpStatusCode.BadRequest, ErrorCode = "PreconditionFailed" };
        var wrapped = new InvalidOperationException("outer", new AmazonS3Exception("inner") { StatusCode = HttpStatusCode.PreconditionFailed });

        Assert.True(CloudflareR2FileSystemMiddleware.TryGetConditionalStatusCode(notModified, out int notModifiedStatus));
        Assert.Equal(StatusCodes.Status304NotModified, notModifiedStatus);
        Assert.True(CloudflareR2FileSystemMiddleware.TryGetConditionalStatusCode(preconditionByCode, out int preconditionStatus));
        Assert.Equal(StatusCodes.Status412PreconditionFailed, preconditionStatus);
        Assert.True(CloudflareR2FileSystemMiddleware.TryGetConditionalStatusCode(wrapped, out int wrappedStatus));
        Assert.Equal(StatusCodes.Status412PreconditionFailed, wrappedStatus);
    }

    /// <summary>
    /// Verifies that a message mentioning a status code is not mistaken for a conditional failure.
    /// </summary>
    [Fact]
    public void TryGetConditionalStatusCode_MessageText_IsIgnored()
    {
        var exception = new AmazonS3Exception("304 Not Modified (PreconditionFailed)") { StatusCode = HttpStatusCode.InternalServerError };

        Assert.False(CloudflareR2FileSystemMiddleware.TryGetConditionalStatusCode(exception, out _));
    }

    /// <summary>
    /// Verifies that a conditional failure reported by R2 with the status code only becomes HTTP 304.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_NotModifiedFromR2_ReturnsNotModified()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client { FailWith = HttpStatusCode.NotModified };
        DefaultHttpContext context = CreateMediaContext();
        context.Request.Headers.IfNoneMatch = CurrentETag;

        await CreateMiddleware(s3Client, services).InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status304NotModified, context.Response.StatusCode);
        Assert.Equal(0, s3Client.ObjectRequestCount);
    }

    /// <summary>
    /// Verifies that disposing the middleware releases its subscription to option changes.
    /// </summary>
    [Fact]
    public void Dispose_ReleasesOptionsSubscription()
    {
        using ServiceProvider services = CreateImageSharpServices();
        using var s3Client = new ConditionalAmazonS3Client();
        var monitor = new TestOptionsMonitor(R2TestInfrastructure.CreateOptions());
        var middleware = new CloudflareR2FileSystemMiddleware(
            monitor,
            new TestUmbracoHostingEnvironment(),
            s3Client,
            services.GetRequiredService<IRequestParser>(),
            services.GetRequiredService<RequestAuthorizationUtilities>());

        Assert.Equal(1, monitor.ActiveSubscriptionCount);

        middleware.Dispose();

        Assert.Equal(0, monitor.ActiveSubscriptionCount);
    }

    /// <summary>
    /// Determines whether a request date condition was set: the AWS SDK returns <see cref="DateTime.MinValue"/>, not
    /// <see langword="null"/>, for a condition that was never assigned.
    /// </summary>
    private static bool IsConditionDateSet(DateTime? value) => value.HasValue && value.Value != default;

    private static DefaultHttpContext CreateMediaContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/media/example.bin";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static ServiceProvider CreateImageSharpServices()
    {
        var services = new ServiceCollection();
        services.AddImageSharp();
        return services.BuildServiceProvider();
    }

    private static CloudflareR2FileSystemMiddleware CreateMiddleware(IAmazonS3 s3Client, IServiceProvider services) =>
        CreateMiddleware(s3Client, services, new CloudflareR2FileSystemOptions { BucketName = "test-bucket", VirtualPath = "~/media" });

    private static CloudflareR2FileSystemMiddleware CreateMiddleware(
        IAmazonS3 s3Client,
        IServiceProvider services,
        CloudflareR2FileSystemOptions options) =>
        new(
            new TestOptionsMonitor(options),
            new TestUmbracoHostingEnvironment(),
            s3Client,
            services.GetRequiredService<IRequestParser>(),
            services.GetRequiredService<RequestAuthorizationUtilities>());

    private sealed class ConditionalAmazonS3Client() : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public int MetadataRequestCount { get; private set; }

        public int ObjectRequestCount { get; private set; }

        public int DisposedResponseStreamCount { get; private set; }

        public ByteRange? LastRequestedRange { get; private set; }

        public GetObjectMetadataRequest? LastMetadataRequest { get; private set; }

        public HttpStatusCode? FailWith { get; init; }

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
            GetObjectMetadataRequest request,
            CancellationToken cancellationToken = default)
        {
            MetadataRequestCount++;
            LastMetadataRequest = request;

            if (FailWith is HttpStatusCode failure)
            {
                return Task.FromException<GetObjectMetadataResponse>(new AmazonS3Exception(string.Empty) { StatusCode = failure });
            }

            // Like R2, an unmet precondition on a HEAD request is reported with the HTTP status only.
            if (IsConditionDateSet(request.UnmodifiedSinceDate) && LastModified > request.UnmodifiedSinceDate!.Value)
            {
                return Task.FromException<GetObjectMetadataResponse>(new AmazonS3Exception("Precondition failed")
                {
                    StatusCode = HttpStatusCode.PreconditionFailed
                });
            }

            var response = new GetObjectMetadataResponse
            {
                ContentLength = Content.Length,
                ETag = CurrentETag,
                LastModified = LastModified
            };
            response.Headers.ContentType = ObjectContentType;
            return Task.FromResult(response);
        }

        public override Task<GetObjectResponse> GetObjectAsync(
            GetObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            ObjectRequestCount++;
            LastRequestedRange = request.ByteRange;

            int start = request.ByteRange is null ? 0 : (int)request.ByteRange.Start;
            // Like R2, a range end beyond the last byte is truncated to the object length.
            int end = request.ByteRange is null ? Content.Length - 1 : (int)Math.Min(request.ByteRange.End, Content.Length - 1);

            return Task.FromResult(new GetObjectResponse
            {
                ResponseStream = new TrackingStream(Content[start..(end + 1)], () => DisposedResponseStreamCount++)
            });
        }
    }

    private sealed class TrackingStream(byte[] buffer, Action onDispose) : MemoryStream(buffer, writable: false)
    {
        private bool _disposed;

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                onDispose();
            }

            base.Dispose(disposing);
        }
    }
}
