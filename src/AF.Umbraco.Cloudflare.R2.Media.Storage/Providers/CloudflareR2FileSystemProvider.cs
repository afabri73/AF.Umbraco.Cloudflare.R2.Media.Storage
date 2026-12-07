using Amazon.S3;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using Umbraco.Cms.Core.Hosting;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Providers
{
    /// <summary>
    /// Creates and caches named Cloudflare R2 filesystem instances.
    /// </summary>
    /// <remarks>
    /// A filesystem already created is replaced by a new instance when its named options change. <see cref="Dispose"/>
    /// releases the subscription to option changes.
    /// </remarks>
    internal sealed class CloudflareR2FileSystemProvider : ICloudflareR2FileSystemProvider, IDisposable
    {
        /// <summary>
        /// Filesystem instances already created, keyed by filesystem name.
        /// </summary>
        private readonly ConcurrentDictionary<string, ICloudflareR2FileSystem> _fileSystems = new();
        /// <summary>
        /// The R2 client shared by every filesystem instance created by this provider.
        /// </summary>
        private readonly IAmazonS3 _r2Client;
        /// <summary>
        /// The named filesystem options.
        /// </summary>
        private readonly IOptionsMonitor<CloudflareR2FileSystemOptions> _optionsMonitor;
        /// <summary>
        /// The hosting environment used to resolve virtual paths.
        /// </summary>
        private readonly IHostingEnvironment _hostingEnvironment;
        /// <summary>
        /// Creates the logger of each filesystem.
        /// </summary>
        private readonly ILoggerFactory _loggerFactory;
        /// <summary>
        /// Resolves the content type stored with uploaded objects.
        /// </summary>
        private readonly IMimeTypeResolver _mimeTypeResolver;
        /// <summary>
        /// Gives the filesystems access to the current request, used to localize user-facing messages.
        /// </summary>
        private readonly IHttpContextAccessor _httpContextAccessor;
        /// <summary>
        /// The subscription to option changes, released when the provider is disposed.
        /// </summary>
        private readonly IDisposable? _optionsChangeSubscription;

        /// <summary>
        /// Initializes a new instance of the <see cref="CloudflareR2FileSystemProvider"/> class.
        /// </summary>
        /// <param name="optionsMonitor">The named filesystem options monitor.</param>
        /// <param name="hostingEnvironment">The hosting environment used for virtual path mapping.</param>
        /// <param name="loggerFactory">The logger factory.</param>
        /// <param name="mimeTypeResolver">The MIME type resolver.</param>
        /// <param name="s3Client">The Cloudflare R2 client.</param>
        /// <param name="httpContextAccessor">Accessor used to resolve request culture data.</param>
        /// <exception cref="ArgumentNullException">A parameter is null.</exception>
        public CloudflareR2FileSystemProvider(IOptionsMonitor<CloudflareR2FileSystemOptions> optionsMonitor, IHostingEnvironment hostingEnvironment,
            ILoggerFactory loggerFactory, IMimeTypeResolver mimeTypeResolver, [FromKeyedServices(CloudflareR2ClientFactory.ServiceKey)] IAmazonS3 s3Client, IHttpContextAccessor httpContextAccessor)
        {
            _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
            _hostingEnvironment = hostingEnvironment ?? throw new ArgumentNullException(nameof(hostingEnvironment));
            _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
            _mimeTypeResolver = mimeTypeResolver ?? throw new ArgumentNullException(nameof(mimeTypeResolver));
            _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
            _r2Client = s3Client ?? throw new ArgumentNullException(nameof(s3Client));

            _optionsChangeSubscription = _optionsMonitor.OnChange(OptionsOnChange);
        }

        /// <summary>
        /// Releases the subscription to option changes.
        /// </summary>
        public void Dispose() => _optionsChangeSubscription?.Dispose();

        /// <summary>
        /// Gets the filesystem registered with the specified name, creating it on first use.
        /// </summary>
        /// <param name="name">The name of the filesystem options to use.</param>
        /// <returns>The cached filesystem instance for <paramref name="name"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
        public ICloudflareR2FileSystem GetFileSystem(string name)
        {
            ArgumentNullException.ThrowIfNull(name);

            return _fileSystems.GetOrAdd(name, CreateInstance);
        }

        /// <summary>
        /// Creates a filesystem from the current options registered with the specified name.
        /// </summary>
        /// <param name="name">The name of the filesystem options.</param>
        /// <returns>A new filesystem instance.</returns>
        private ICloudflareR2FileSystem CreateInstance(string name)
        {
            var options = _optionsMonitor.Get(name);

            return CreateInstance(options);
        }

        /// <summary>
        /// Creates a filesystem from the specified options and the dependencies shared by this provider.
        /// </summary>
        /// <param name="options">The filesystem options.</param>
        /// <returns>A new filesystem instance.</returns>
        private ICloudflareR2FileSystem CreateInstance(CloudflareR2FileSystemOptions options)
        {
            return new CloudflareR2FileSystem(options, _hostingEnvironment,
                _loggerFactory.CreateLogger<CloudflareR2FileSystem>(), _mimeTypeResolver, _r2Client, _httpContextAccessor);
        }

        /// <summary>
        /// Replaces a filesystem already created when its options change.
        /// </summary>
        /// <param name="options">The new options.</param>
        /// <param name="name">The name of the changed options.</param>
        private void OptionsOnChange(CloudflareR2FileSystemOptions options, string? name)
        {
            if (name is not null && _fileSystems.ContainsKey(name))
            {
                _fileSystems[name] = CreateInstance(options);
            }
        }
    }
}
