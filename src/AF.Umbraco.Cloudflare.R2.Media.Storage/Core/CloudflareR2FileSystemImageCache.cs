using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp.Web;
using SixLabors.ImageSharp.Web.Caching;
using SixLabors.ImageSharp.Web.Caching.AWS;
using SixLabors.ImageSharp.Web.Resolvers;
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Core
{
    /// <summary>
    /// Persists ImageSharp cache entries in R2. Expired entries are removed by
    /// <see cref="CloudflareR2CacheRetentionHostedService"/>, outside the request pipeline.
    /// </summary>
    /// <remarks>
    /// The underlying <see cref="AWSS3StorageCache"/> owns an R2 client created by <see cref="CloudflareR2ClientFactory"/>.
    /// When the bucket of the named options changes, a new cache replaces it and the previous one, with its client, is
    /// disposed; a change of the cache prefix only updates the key prefix. <see cref="Dispose()"/> releases the current
    /// cache and the subscription to option changes.
    /// </remarks>
    public class CloudflareR2FileSystemImageCache : IImageCache, IDisposable
    {
        /// <summary>
        /// Standard log prefix used by this package.
        /// </summary>
        private const string LogPrefix = "[AFUCR2MS]";
        /// <summary>
        /// Named filesystem registration used to resolve options.
        /// </summary>
        private readonly string _name;
        /// <summary>
        /// Service provider used by the ImageSharp cache internals.
        /// </summary>
        private readonly IServiceProvider _serviceProvider;
        /// <summary>
        /// The R2 account and API token settings used to create the cache client.
        /// </summary>
        private readonly CloudflareR2ConnectionOptions _connectionOptions;
        /// <summary>
        /// Logger for operational diagnostics.
        /// </summary>
        private readonly ILogger<CloudflareR2FileSystemImageCache> _logger;
        /// <summary>
        /// The subscription to option changes, released when the cache is disposed.
        /// </summary>
        private readonly IDisposable? _optionsChangeSubscription;
        /// <summary>
        /// Synchronizes the replacement of <see cref="_state"/> when the options change.
        /// </summary>
        private readonly Lock _stateLock = new();
        /// <summary>
        /// The current underlying cache, bucket and cache prefix, replaced as a whole when the options change.
        /// </summary>
        private volatile CacheState _state;
        /// <summary>
        /// Whether <see cref="Dispose()"/> has run.
        /// </summary>
        private bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="CloudflareR2FileSystemImageCache" /> class for the media filesystem.
        /// </summary>
        /// <param name="options">The named R2 filesystem options.</param>
        /// <param name="connectionOptions">The R2 account and API token settings.</param>
        /// <param name="serviceProvider">The service provider used by the ImageSharp AWS cache.</param>
        /// <param name="logger">The logger.</param>
        /// <exception cref="ArgumentNullException">A parameter is null.</exception>
        public CloudflareR2FileSystemImageCache(
            IOptionsMonitor<CloudflareR2FileSystemOptions> options,
            IOptions<CloudflareR2ConnectionOptions> connectionOptions,
            IServiceProvider serviceProvider,
            ILogger<CloudflareR2FileSystemImageCache> logger)
            : this(CloudflareR2FileSystemOptions.MediaFileSystemName, options, connectionOptions, serviceProvider, logger)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="CloudflareR2FileSystemImageCache" /> class for a named R2 filesystem.
        /// </summary>
        /// <param name="name">The name of the R2 filesystem whose options are used.</param>
        /// <param name="options">The named R2 filesystem options.</param>
        /// <param name="connectionOptions">The R2 account and API token settings.</param>
        /// <param name="serviceProvider">The service provider used by the ImageSharp AWS cache.</param>
        /// <param name="logger">The logger.</param>
        /// <exception cref="ArgumentNullException">A parameter is null.</exception>
        protected CloudflareR2FileSystemImageCache(
            string name,
            IOptionsMonitor<CloudflareR2FileSystemOptions> options,
            IOptions<CloudflareR2ConnectionOptions> connectionOptions,
            IServiceProvider serviceProvider,
            ILogger<CloudflareR2FileSystemImageCache> logger)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(connectionOptions);

            _name = name ?? throw new ArgumentNullException(nameof(name));
            _connectionOptions = connectionOptions.Value;
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));

            CloudflareR2FileSystemOptions fileSystemOptions = options.Get(name);
            _state = new CacheState(CreateStorageCache(fileSystemOptions.BucketName), fileSystemOptions.BucketName, GetCachePrefix(fileSystemOptions));
            _optionsChangeSubscription = options.OnChange(OptionsOnChange);
        }

        /// <summary>
        /// Retrieves an existing cache entry for the provided key.
        /// </summary>
        /// <param name="key">The ImageSharp cache key.</param>
        /// <returns>A task containing the cache resolver, or <see langword="null"/> when the entry does not exist.</returns>
        public async Task<IImageCacheResolver?> GetAsync(string key)
        {
            CacheState state = _state;

            return await state.Cache.GetAsync(BuildCacheKey(state.CachePrefix, key)).ConfigureAwait(false);
        }

        /// <summary>
        /// Stores a cache entry in R2.
        /// </summary>
        /// <param name="key">The ImageSharp cache key.</param>
        /// <param name="stream">The transformed image.</param>
        /// <param name="metadata">The cache metadata.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        /// <exception cref="CloudflareR2UserAlertException">The entry could not be written; the message is localized.</exception>
        public Task SetAsync(string key, Stream stream, ImageCacheMetadata metadata)
        {
            CacheState state = _state;

            return SetCoreAsync(state, BuildCacheKey(state.CachePrefix, key), stream, metadata);
        }

        /// <summary>
        /// Releases the current underlying cache and the subscription to option changes.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the current underlying cache and the subscription to option changes.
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
                lock (_stateLock)
                {
                    _state.Cache.Dispose();
                }
            }

            _disposed = true;
        }

        /// <summary>
        /// Applies the changed options: replaces the underlying cache when the bucket changes, otherwise updates the cache prefix.
        /// </summary>
        /// <param name="options">The new options.</param>
        /// <param name="name">The name of the changed options.</param>
        private void OptionsOnChange(CloudflareR2FileSystemOptions options, string? name)
        {
            if (!string.Equals(name, _name, StringComparison.Ordinal)) return;

            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                CacheState current = _state;
                string cachePrefix = GetCachePrefix(options);

                if (string.Equals(current.BucketName, options.BucketName, StringComparison.Ordinal))
                {
                    _state = current with { CachePrefix = cachePrefix };
                    return;
                }

                _state = new CacheState(CreateStorageCache(options.BucketName), options.BucketName, cachePrefix);
                current.Cache.Dispose();
            }
        }

        /// <summary>
        /// Writes a cache entry and converts write failures into a localized user alert.
        /// </summary>
        /// <param name="state">The cache state read when the request started.</param>
        /// <param name="cacheAndKey">The full R2 key of the entry.</param>
        /// <param name="stream">The transformed image.</param>
        /// <param name="metadata">The cache metadata.</param>
        /// <returns>A task that completes when the entry has been written.</returns>
        private async Task SetCoreAsync(CacheState state, string cacheAndKey, Stream stream, ImageCacheMetadata metadata)
        {
            try
            {
                await state.Cache.SetAsync(cacheAndKey, stream, metadata).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string fileName = Path.GetFileName(cacheAndKey);
                string userFriendlyName = string.IsNullOrWhiteSpace(fileName) ? "image" : fileName;

                _logger.LogError(ex,
                    "{LogPrefix} R2 cache write failed. Bucket={Bucket}; CacheKey={CacheKey}; ExceptionType={ExceptionType}; InnerExceptionType={InnerExceptionType}; InnerExceptionMessage={InnerExceptionMessage}",
                    LogPrefix,
                    state.BucketName,
                    cacheAndKey,
                    ex.GetType().FullName,
                    ex.InnerException?.GetType().FullName ?? "none",
                    ex.InnerException?.Message ?? "none");

                throw new CloudflareR2UserAlertException(
                    CloudflareR2Localization.GetMessage(CloudflareR2Localization.CacheToR2FailedMessage, CultureInfo.CurrentUICulture, userFriendlyName),
                    ex);
            }
        }

        /// <summary>
        /// Creates the ImageSharp AWS cache for a bucket, with an R2 client that has the endpoint, signing region and
        /// checksum settings of the media filesystem.
        /// </summary>
        /// <param name="bucketName">The R2 bucket.</param>
        /// <returns>The new cache; it owns and disposes its R2 client.</returns>
        private AWSS3StorageCache CreateStorageCache(string bucketName)
        {
            var cacheOptions = new AWSS3StorageCacheOptions
            {
                BucketName = bucketName,
                S3ClientFactory = (_, _) => new AmazonS3BucketClient(bucketName, CloudflareR2ClientFactory.CreateClient(_connectionOptions), true)
            };

            return new AWSS3StorageCache(Microsoft.Extensions.Options.Options.Create(cacheOptions), _serviceProvider);
        }

        /// <summary>
        /// Gets the normalized cache prefix of the options.
        /// </summary>
        /// <param name="options">The filesystem options.</param>
        /// <returns>The normalized cache prefix.</returns>
        private static string GetCachePrefix(CloudflareR2FileSystemOptions options) =>
            CloudflareR2FileSystemOptions.NormalizeBucketPrefix(options.CacheBucketPrefix, CloudflareR2FileSystemOptions.DefaultCacheBucketPrefix);

        /// <summary>
        /// Builds the R2 object key of a cache entry by placing the ImageSharp key under the cache prefix.
        /// </summary>
        /// <param name="cachePrefix">The normalized cache prefix.</param>
        /// <param name="key">The ImageSharp cache key; leading slashes are removed and backslashes become slashes.</param>
        /// <returns>The cache entry key under the cache prefix.</returns>
        private static string BuildCacheKey(string cachePrefix, string key) =>
            string.Concat(cachePrefix.TrimEnd('/'), "/", key.TrimStart('/').Replace("\\", "/", StringComparison.Ordinal));

        /// <summary>
        /// The underlying cache with the bucket and cache prefix it serves.
        /// </summary>
        /// <param name="Cache">The ImageSharp AWS cache.</param>
        /// <param name="BucketName">The bucket of <paramref name="Cache"/>.</param>
        /// <param name="CachePrefix">The normalized cache prefix.</param>
        private sealed record CacheState(AWSS3StorageCache Cache, string BucketName, string CachePrefix);
    }
}
