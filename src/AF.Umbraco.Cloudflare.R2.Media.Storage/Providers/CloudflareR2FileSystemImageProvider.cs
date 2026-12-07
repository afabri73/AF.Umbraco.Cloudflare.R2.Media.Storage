using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp.Web;
using SixLabors.ImageSharp.Web.Providers;
using SixLabors.ImageSharp.Web.Resolvers;
using System;
using System.Net;
using System.Threading.Tasks;
using Umbraco.Cms.Core.Hosting;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Providers
{
    /// <summary>
    /// Resolves source media streams from R2 for ImageSharp processing.
    /// </summary>
    /// <remarks>
    /// The media path and bucket are refreshed when the named options change; the change subscription is released by
    /// <see cref="Dispose()"/>.
    /// </remarks>
    public class CloudflareR2FileSystemImageProvider : IImageProvider, IDisposable
    {
        /// <summary>
        /// Gets the named R2 filesystem configuration used by this provider.
        /// </summary>
        private readonly string _name;
        /// <summary>
        /// The R2 bucket that stores the source media.
        /// </summary>
        private volatile string _bucketName;
        /// <summary>
        /// Provides the filesystem that resolves media paths and opens source streams.
        /// </summary>
        private readonly ICloudflareR2FileSystemProvider _fileSystemProvider;
        /// <summary>
        /// The absolute media virtual path, for example <c>/media</c>, matched by the default <see cref="Match"/> function.
        /// </summary>
        private volatile string _rootPath;
        /// <summary>
        /// Recognizes the image extensions supported by ImageSharp.
        /// </summary>
        private readonly FormatUtilities _formatUtilities;
        /// <summary>
        /// The R2 client used to read source object metadata.
        /// </summary>
        private readonly IAmazonS3 _s3Client;

        /// <summary>
        /// The hosting environment used to resolve the media virtual path.
        /// </summary>
        private readonly IHostingEnvironment _hostingEnvironment;
        /// <summary>
        /// The subscription to option changes, released when the provider is disposed.
        /// </summary>
        private readonly IDisposable? _optionsChangeSubscription;
        /// <summary>
        /// A match function that replaces the default media path match, when set.
        /// </summary>
        private Func<HttpContext, bool>? _match;
        /// <summary>
        /// Whether <see cref="Dispose()"/> has run.
        /// </summary>
        private bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="CloudflareR2FileSystemImageProvider" /> class.
        /// </summary>
        /// <param name="options">The named filesystem options.</param>
        /// <param name="fileSystemProvider">The filesystem provider.</param>
        /// <param name="hostingEnvironment">The hosting environment.</param>
        /// <param name="formatUtilities">The ImageSharp format utilities.</param>
        /// <param name="s3Client">The package-owned R2 client.</param>
        /// <exception cref="ArgumentNullException">A parameter is null.</exception>
        public CloudflareR2FileSystemImageProvider(IOptionsMonitor<CloudflareR2FileSystemOptions> options, ICloudflareR2FileSystemProvider fileSystemProvider, IHostingEnvironment hostingEnvironment, FormatUtilities formatUtilities, [FromKeyedServices(CloudflareR2ClientFactory.ServiceKey)] IAmazonS3 s3Client)
            : this(CloudflareR2FileSystemOptions.MediaFileSystemName, options, fileSystemProvider, hostingEnvironment, formatUtilities, s3Client)
        { }

        /// <summary>
        /// Creates a new instance of <see cref="CloudflareR2FileSystemImageProvider" />.
        /// </summary>
        /// <param name="name">The name of the R2 filesystem configuration.</param>
        /// <param name="options">The named filesystem options.</param>
        /// <param name="fileSystemProvider">The filesystem provider.</param>
        /// <param name="hostingEnvironment">The hosting environment.</param>
        /// <param name="formatUtilities">The ImageSharp format utilities.</param>
        /// <param name="s3Client">The package-owned R2 client.</param>
        /// <exception cref="ArgumentNullException">A parameter is null.</exception>
        protected CloudflareR2FileSystemImageProvider(string name, IOptionsMonitor<CloudflareR2FileSystemOptions> options, ICloudflareR2FileSystemProvider fileSystemProvider, IHostingEnvironment hostingEnvironment, FormatUtilities formatUtilities, IAmazonS3 s3Client)
        {
            ArgumentNullException.ThrowIfNull(options);

            _name = name ?? throw new ArgumentNullException(nameof(name));
            _hostingEnvironment = hostingEnvironment ?? throw new ArgumentNullException(nameof(hostingEnvironment));
            _fileSystemProvider = fileSystemProvider ?? throw new ArgumentNullException(nameof(fileSystemProvider));
            _formatUtilities = formatUtilities ?? throw new ArgumentNullException(nameof(formatUtilities));
            _s3Client = s3Client ?? throw new ArgumentNullException(nameof(s3Client));

            var fileSystemOptions = options.Get(name);
            _rootPath = hostingEnvironment.ToAbsolute(fileSystemOptions.VirtualPath);
            _bucketName = fileSystemOptions.BucketName;

            _optionsChangeSubscription = options.OnChange(OptionsOnChange);
        }

        /// <summary>
        /// Determines whether the request targets a supported image extension.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <returns><see langword="true" /> when the request contains a supported extension; otherwise, <see langword="false" />.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
        public bool IsValidRequest(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            return _formatUtilities.TryGetExtensionFromUri(context.Request.GetDisplayUrl(), out _);
        }

        /// <summary>
        /// Resolves an existing R2 object for ImageSharp processing.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <returns>A resolver for an existing object, or <see langword="null" /> when R2 returns HTTP 404.</returns>
        /// <remarks>Authorization failures are propagated so IAM configuration errors remain observable.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
        public Task<IImageResolver?> GetAsync(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            return GetResolverAsync(context);
        }

        /// <summary>
        /// Performs the R2 metadata lookup and creates a resolver that reuses the response.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <returns>The resolver, or <see langword="null"/> when the object does not exist.</returns>
        private async Task<IImageResolver?> GetResolverAsync(HttpContext context)
        {
            ICloudflareR2FileSystem fileSystem = _fileSystemProvider.GetFileSystem(_name);
            string path = context.Request.Path.Value ?? string.Empty;
            var request = new GetObjectMetadataRequest
            {
                BucketName = _bucketName,
                Key = fileSystem.ResolveBucketPath(path)
            };

            try
            {
                GetObjectMetadataResponse response = await _s3Client
                    .GetObjectMetadataAsync(request, context.RequestAborted)
                    .ConfigureAwait(false);
                var metadata = new ImageMetadata(
                    new DateTimeOffset(response.LastModified ?? DateTime.UtcNow).UtcDateTime,
                    response.ContentLength);

                return new CloudflareR2MediaImageResolver(fileSystem, path, metadata);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        /// <summary>
        /// Gets the processing behavior: only requests with ImageSharp commands are processed; the middleware serves the others.
        /// </summary>
        public ProcessingBehavior ProcessingBehavior => ProcessingBehavior.CommandOnly;

        /// <summary>
        /// Gets or sets the request match function used to determine whether this provider should handle a request.
        /// </summary>
        public Func<HttpContext, bool> Match
        {
            get => _match ?? IsMatch;
            set => _match = value;
        }

        /// <summary>
        /// Default <see cref="Match"/> function: determines whether the request path is under the media root path.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <returns><see langword="true" /> when the request path starts with the media root path, ignoring case; otherwise, <see langword="false" />.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
        private bool IsMatch(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            return context.Request.Path.StartsWithSegments(_rootPath, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Releases the subscription to option changes.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the subscription to option changes.
        /// </summary>
        /// <param name="disposing"><see langword="true"/> when called from <see cref="Dispose()"/>.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            if (disposing)
            {
                _optionsChangeSubscription?.Dispose();
            }

            _disposed = true;
        }

        /// <summary>
        /// Applies updated options when configuration changes are detected.
        /// </summary>
        /// <param name="options">The new options.</param>
        /// <param name="name">The name of the changed options.</param>
        private void OptionsOnChange(CloudflareR2FileSystemOptions options, string? name)
        {
            if (!string.Equals(name, _name, StringComparison.Ordinal)) return;

            _rootPath = _hostingEnvironment.ToAbsolute(options.VirtualPath);
            _bucketName = options.BucketName;
        }
    }
}
