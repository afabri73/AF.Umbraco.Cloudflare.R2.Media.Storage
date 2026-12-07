using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Services
{
    /// <summary>
    /// Verifies R2 bucket connectivity at startup and blocks application boot on failure.
    /// </summary>
    /// <remarks>
    /// The check is skipped when <see cref="CloudflareR2FileSystemOptions.StartupConnectivityCheckEnabled"/> is <c>false</c>.
    /// </remarks>
    /// <param name="s3Client">The package R2 client, resolved with the <see cref="CloudflareR2ClientFactory.ServiceKey"/> key.</param>
    /// <param name="options">The named filesystem options; the media filesystem options provide the bucket to check.</param>
    /// <param name="logger">The logger that records the check result.</param>
    internal sealed class CloudflareR2StartupConnectivityHostedService(
        [FromKeyedServices(CloudflareR2ClientFactory.ServiceKey)] IAmazonS3 s3Client,
        IOptionsMonitor<CloudflareR2FileSystemOptions> options,
        ILogger<CloudflareR2StartupConnectivityHostedService> logger) : IHostedService
    {
        /// <summary>
        /// Prefix that identifies the package log entries.
        /// </summary>
        private const string LogPrefix = "[AFUCR2MS]";
        /// <summary>
        /// The package R2 client used for the connectivity check.
        /// </summary>
        private readonly IAmazonS3 _s3Client = s3Client;
        /// <summary>
        /// The named filesystem options.
        /// </summary>
        private readonly IOptionsMonitor<CloudflareR2FileSystemOptions> _options = options;
        /// <summary>
        /// The logger that records the check result.
        /// </summary>
        private readonly ILogger<CloudflareR2StartupConnectivityHostedService> _logger = logger;

        /// <summary>
        /// Validates startup connectivity against the configured media bucket, unless the check is disabled.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when validation is finished.</returns>
        /// <exception cref="InvalidOperationException">The bucket name is missing.</exception>
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            CloudflareR2FileSystemOptions mediaOptions = _options.Get(CloudflareR2FileSystemOptions.MediaFileSystemName);
            if (!mediaOptions.StartupConnectivityCheckEnabled)
            {
                _logger.LogWarning("{LogPrefix} R2 startup connectivity check is disabled by configuration.", LogPrefix);
                return;
            }

            string bucketName = mediaOptions.BucketName;

            if (string.IsNullOrWhiteSpace(bucketName))
            {
                _logger.LogCritical(
                    "{LogPrefix} Missing required bucket configuration for {FileSystemName}.",
                    LogPrefix,
                    CloudflareR2FileSystemOptions.MediaFileSystemName);
                throw new InvalidOperationException(
                    $"{LogPrefix} Missing required bucket configuration for {CloudflareR2FileSystemOptions.MediaFileSystemName}.");
            }

            try
            {
                // A single-key listing needs only object-level permissions, which bucket-scoped
                // R2 API tokens grant, unlike bucket-level operations.
                await _s3Client.ListObjectsV2Async(
                    new ListObjectsV2Request { BucketName = bucketName, MaxKeys = 1 },
                    cancellationToken).ConfigureAwait(false);

                _logger.LogInformation("{LogPrefix} R2 startup connectivity check passed for bucket {BucketName}.", LogPrefix, bucketName);
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "{LogPrefix} R2 startup connectivity check failed for bucket {BucketName}. Application startup is blocked.", LogPrefix, bucketName);
                throw;
            }
        }

        /// <summary>
        /// Stops the hosted service.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A completed task.</returns>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
