using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Interfaces;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Providers;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Resolvers;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Hosting;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Provides reusable R2 and hosting test doubles for filesystem and ImageSharp regression tests.
/// </summary>
internal static class R2TestInfrastructure
{
    /// <summary>
    /// Creates the standard named filesystem options used by R2 regression tests.
    /// </summary>
    /// <returns>The configured test options.</returns>
    internal static CloudflareR2FileSystemOptions CreateOptions() =>
        new()
        {
            BucketName = "test-bucket",
            VirtualPath = "~/media"
        };

    /// <summary>
    /// Creates a real filesystem instance backed by the supplied test R2 client.
    /// </summary>
    /// <param name="s3Client">The test R2 client.</param>
    /// <returns>The configured filesystem.</returns>
    internal static CloudflareR2FileSystem CreateFileSystem(IAmazonS3 s3Client) =>
        CreateFileSystem(s3Client, CreateOptions());

    /// <summary>
    /// Creates a real filesystem instance with the supplied options, backed by the supplied test R2 client.
    /// </summary>
    /// <param name="s3Client">The test R2 client.</param>
    /// <param name="options">The filesystem options.</param>
    /// <returns>The configured filesystem.</returns>
    internal static CloudflareR2FileSystem CreateFileSystem(IAmazonS3 s3Client, CloudflareR2FileSystemOptions options) =>
        new(
            options,
            new TestUmbracoHostingEnvironment(),
            NullLogger<CloudflareR2FileSystem>.Instance,
            new TestMimeTypeResolver(),
            s3Client,
            new HttpContextAccessor());
}

/// <summary>
/// Records AWS requests and allows each asynchronous response to be configured independently.
/// </summary>
internal sealed class TestAmazonS3Client : AmazonS3Client
{
    /// <summary>
    /// Initializes a client that never uses network credentials.
    /// </summary>
    internal TestAmazonS3Client()
        : base(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
    }

    internal Func<GetObjectMetadataRequest, CancellationToken, Task<GetObjectMetadataResponse>>? MetadataHandler { get; init; }

    internal Func<GetObjectRequest, CancellationToken, Task<GetObjectResponse>>? ObjectHandler { get; init; }

    internal Func<ListObjectsRequest, CancellationToken, Task<ListObjectsResponse>>? ListHandler { get; init; }

    internal Func<DeleteObjectRequest, CancellationToken, Task<DeleteObjectResponse>>? DeleteHandler { get; init; }

    internal Func<DeleteObjectsRequest, CancellationToken, Task<DeleteObjectsResponse>>? DeleteObjectsHandler { get; init; }

    internal List<PutObjectRequest> PutRequests { get; } = [];

    /// <summary>
    /// Gets the content of every uploaded object, read when the upload request is received.
    /// </summary>
    internal List<byte[]> PutContents { get; } = [];

    internal List<string> ListPrefixes { get; } = [];

    internal List<string[]> DeleteObjectsBatches { get; } = [];

    internal List<InitiateMultipartUploadRequest> InitiateMultipartRequests { get; } = [];

    internal List<long> UploadedPartSizes { get; } = [];

    internal int CompleteMultipartRequestCount { get; private set; }

    internal int MetadataRequestCount { get; private set; }

    internal int ObjectRequestCount { get; private set; }

    internal int ListRequestCount { get; private set; }

    internal int ListV2RequestCount { get; private set; }

    internal int DeleteRequestCount { get; private set; }

    internal string? LastMetadataRequestKey { get; private set; }

    internal string? LastMetadataRequestBucket { get; private set; }

    internal string? LastObjectRequestKey { get; private set; }

    internal CancellationToken LastMetadataCancellationToken { get; private set; }

    public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
        GetObjectMetadataRequest request,
        CancellationToken cancellationToken = default)
    {
        MetadataRequestCount++;
        LastMetadataRequestKey = request.Key;
        LastMetadataRequestBucket = request.BucketName;
        LastMetadataCancellationToken = cancellationToken;
        return MetadataHandler?.Invoke(request, cancellationToken)
            ?? Task.FromResult(new GetObjectMetadataResponse());
    }

    public override Task<GetObjectResponse> GetObjectAsync(
        GetObjectRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectRequestCount++;
        LastObjectRequestKey = request.Key;
        return ObjectHandler?.Invoke(request, cancellationToken)
            ?? Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream() });
    }

    public override Task<ListObjectsResponse> ListObjectsAsync(
        ListObjectsRequest request,
        CancellationToken cancellationToken = default)
    {
        ListRequestCount++;
        ListPrefixes.Add(request.Prefix);
        return ListHandler?.Invoke(request, cancellationToken)
            ?? Task.FromResult(new ListObjectsResponse());
    }

    public override Task<ListObjectsV2Response> ListObjectsV2Async(
        ListObjectsV2Request request,
        CancellationToken cancellationToken = default)
    {
        ListV2RequestCount++;
        return Task.FromResult(new ListObjectsV2Response());
    }

    public override Task<PutObjectResponse> PutObjectAsync(
        PutObjectRequest request,
        CancellationToken cancellationToken = default)
    {
        PutRequests.Add(request);
        if (request.InputStream != null)
        {
            long position = request.InputStream.CanSeek ? request.InputStream.Position : 0;
            using var copy = new MemoryStream();
            request.InputStream.CopyTo(copy);
            PutContents.Add(copy.ToArray());
            if (request.InputStream.CanSeek)
            {
                request.InputStream.Position = position;
            }
        }

        return Task.FromResult(new PutObjectResponse());
    }

    public override Task<DeleteObjectsResponse> DeleteObjectsAsync(
        DeleteObjectsRequest request,
        CancellationToken cancellationToken = default)
    {
        DeleteObjectsBatches.Add([.. request.Objects.Select(o => o.Key)]);
        return DeleteObjectsHandler?.Invoke(request, cancellationToken)
            ?? Task.FromResult(new DeleteObjectsResponse());
    }

    public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(
        InitiateMultipartUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        InitiateMultipartRequests.Add(request);
        return Task.FromResult(new InitiateMultipartUploadResponse { UploadId = "test-upload", BucketName = request.BucketName, Key = request.Key });
    }

    public override Task<UploadPartResponse> UploadPartAsync(
        UploadPartRequest request,
        CancellationToken cancellationToken = default)
    {
        using var copy = new MemoryStream();
        request.InputStream.CopyTo(copy);
        lock (UploadedPartSizes)
        {
            UploadedPartSizes.Add(copy.Length);
        }

        return Task.FromResult(new UploadPartResponse { PartNumber = request.PartNumber, ETag = $"\"part-{request.PartNumber}\"" });
    }

    public override Task<CompleteMultipartUploadResponse> CompleteMultipartUploadAsync(
        CompleteMultipartUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        CompleteMultipartRequestCount++;
        return Task.FromResult(new CompleteMultipartUploadResponse());
    }

    public override Task<DeleteObjectResponse> DeleteObjectAsync(
        DeleteObjectRequest request,
        CancellationToken cancellationToken = default)
    {
        DeleteRequestCount++;
        return DeleteHandler?.Invoke(request, cancellationToken)
            ?? Task.FromResult(new DeleteObjectResponse());
    }
}

/// <summary>
/// Supplies one filesystem instance for a named provider lookup.
/// </summary>
/// <param name="fileSystem">The filesystem returned for every name.</param>
internal sealed class StaticFileSystemProvider(ICloudflareR2FileSystem fileSystem) : ICloudflareR2FileSystemProvider
{
    public ICloudflareR2FileSystem GetFileSystem(string name) => fileSystem;
}

/// <summary>
/// Supplies fixed named options to components under test and records their subscriptions to option changes.
/// </summary>
/// <param name="options">The options returned for every name.</param>
internal sealed class TestOptionsMonitor(CloudflareR2FileSystemOptions options) : IOptionsMonitor<CloudflareR2FileSystemOptions>
{
    private readonly List<Subscription> _subscriptions = [];

    public CloudflareR2FileSystemOptions CurrentValue => options;

    /// <summary>
    /// Gets the number of subscriptions that have not been disposed.
    /// </summary>
    internal int ActiveSubscriptionCount => _subscriptions.Count(subscription => !subscription.Disposed);

    public CloudflareR2FileSystemOptions Get(string? name) => options;

    public IDisposable OnChange(Action<CloudflareR2FileSystemOptions, string?> listener)
    {
        var subscription = new Subscription(listener);
        _subscriptions.Add(subscription);
        return subscription;
    }

    /// <summary>
    /// Notifies every active subscription of changed options.
    /// </summary>
    /// <param name="changed">The new options.</param>
    /// <param name="name">The name of the changed options.</param>
    internal void RaiseChange(CloudflareR2FileSystemOptions changed, string name)
    {
        foreach (Subscription subscription in _subscriptions.Where(subscription => !subscription.Disposed).ToArray())
        {
            subscription.Listener(changed, name);
        }
    }

    private sealed class Subscription(Action<CloudflareR2FileSystemOptions, string?> listener) : IDisposable
    {
        internal Action<CloudflareR2FileSystemOptions, string?> Listener { get; } = listener;

        internal bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}

/// <summary>
/// Resolves a stable binary content type for filesystem tests.
/// </summary>
internal sealed class TestMimeTypeResolver : IMimeTypeResolver
{
    public string Resolve(string path) => "application/octet-stream";
}

/// <summary>
/// Maps Umbraco virtual paths without requiring a running host.
/// </summary>
internal sealed class TestUmbracoHostingEnvironment : IHostingEnvironment
{
    public string ApplicationId => "test";

    public string ApplicationPhysicalPath => "/";

    public string ApplicationVirtualPath => "/";

    public string SiteName => "test";

    public string LocalTempPath => "/tmp";

    public bool IsHosted => true;

    public bool IsDebugMode => false;

    public Uri ApplicationMainUrl => new("https://example.com/");

    public string MapPathWebRoot(string path) => path;

    public string MapPathContentRoot(string path) => path;

    public string ToAbsolute(string virtualPath) => virtualPath.StartsWith("~/", StringComparison.Ordinal)
        ? "/" + virtualPath[2..]
        : virtualPath;

    public void EnsureApplicationMainUrl(Uri? currentApplicationUrl)
    {
    }
}

/// <summary>
/// Provides ImageSharp with minimal host paths and inert file providers.
/// </summary>
internal sealed class TestWebHostEnvironment : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "AF.Umbraco.Cloudflare.R2.Media.Storage.Tests";

    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

    public string WebRootPath { get; set; } = Path.GetTempPath();

    public string EnvironmentName { get; set; } = Microsoft.Extensions.Hosting.Environments.Development;

    public string ContentRootPath { get; set; } = Path.GetTempPath();

    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

/// <summary>
/// Records the log entries written by a component under test.
/// </summary>
/// <typeparam name="T">The category type.</typeparam>
internal sealed class TestLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
{
    /// <summary>
    /// Gets the recorded entries, in write order.
    /// </summary>
    internal List<TestLogEntry> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

    public void Log<TState>(
        Microsoft.Extensions.Logging.LogLevel logLevel,
        Microsoft.Extensions.Logging.EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        IReadOnlyList<KeyValuePair<string, object?>> properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
        Entries.Add(new TestLogEntry(logLevel, formatter(state, exception), exception, properties));
    }
}

/// <summary>
/// One log entry recorded by <see cref="TestLogger{T}"/>.
/// </summary>
/// <param name="Level">The log level.</param>
/// <param name="Message">The formatted message.</param>
/// <param name="Exception">The logged exception, if any.</param>
/// <param name="Properties">The structured properties, including the message template.</param>
internal sealed record TestLogEntry(
    Microsoft.Extensions.Logging.LogLevel Level,
    string Message,
    Exception? Exception,
    IReadOnlyList<KeyValuePair<string, object?>> Properties);
