using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Umbraco.Cms.Core.Sync;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Services
{

    /// <summary>
    /// Periodically removes expired objects from the R2 cache prefix of the media filesystem, outside the request pipeline.
    /// </summary>
    /// <remarks>
    /// The sweep runs only on the Umbraco server whose role is <see cref="ServerRole.Single"/> or
    /// <see cref="ServerRole.SchedulingPublisher"/>, so that a load-balanced environment cleans the shared bucket once.
    /// Settings are read from <see cref="CloudflareR2FileSystemOptions.CacheRetention"/> before every sweep, so configuration
    /// changes apply from the next cycle. A failed sweep, including an R2 timeout or a cancelled AWS request, is logged as a
    /// warning and retried at the next interval: only the host shutdown ends the loop. Expired objects are deleted one listing
    /// page at a time, so memory use does not grow with the size of the cache.
    /// </remarks>
    /// <param name="options">The named R2 filesystem options.</param>
    /// <param name="s3Client">The package-owned R2 client.</param>
    /// <param name="serverRoleAccessor">The accessor of the current Umbraco server role.</param>
    /// <param name="logger">The logger used to report failed sweeps.</param>
    internal sealed class CloudflareR2CacheRetentionHostedService(
        IOptionsMonitor<CloudflareR2FileSystemOptions> options,
        [FromKeyedServices(CloudflareR2ClientFactory.ServiceKey)] IAmazonS3 s3Client,
        IServerRoleAccessor serverRoleAccessor,
        ILogger<CloudflareR2CacheRetentionHostedService> logger) : BackgroundService
    {
        /// <summary>
        /// Standard log prefix used by this package.
        /// </summary>
        private const string LogPrefix = "[AFUCR2MS]";

        /// <summary>
        /// Longest single wait passed to <see cref="Task.Delay(TimeSpan, CancellationToken)"/>, below its limit of about
        /// 49.7 days, so that every configurable sweep interval can be awaited.
        /// </summary>
        internal static readonly TimeSpan MaximumDelayChunk = TimeSpan.FromDays(24);

        /// <summary>
        /// Runs the cleanup loop until the host stops.
        /// </summary>
        /// <param name="stoppingToken">The token signalled when the host stops.</param>
        /// <returns>A task that completes when the host stops.</returns>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            CloudflareR2CacheRetentionOptions startupRetention = GetRetentionOptions();

            try
            {
                await DelayAsync(TimeSpan.FromSeconds(Math.Max(startupRetention.StartupDelaySeconds, 0)), stoppingToken).ConfigureAwait(false);

                while (!stoppingToken.IsCancellationRequested)
                {
                    CloudflareR2FileSystemOptions fileSystemOptions = options.Get(CloudflareR2FileSystemOptions.MediaFileSystemName);
                    CacheRetentionSchedule schedule = CacheRetentionSchedule.From(fileSystemOptions.CacheRetention);

                    if (schedule.Enabled && IsSchedulingServer(serverRoleAccessor.CurrentServerRole))
                    {
                        await RunSweepAsync(fileSystemOptions, schedule, stoppingToken).ConfigureAwait(false);
                    }

                    await DelayAsync(schedule.SweepInterval, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // The host is stopping: the loop ends without further work.
            }
        }

        /// <summary>
        /// Runs one cleanup sweep and logs its failure, so that the next sweep is attempted.
        /// </summary>
        /// <param name="fileSystemOptions">The media filesystem options.</param>
        /// <param name="schedule">The effective schedule.</param>
        /// <param name="stoppingToken">The token signalled when the host stops.</param>
        /// <returns>A task that completes when the sweep has ended.</returns>
        /// <exception cref="OperationCanceledException">The host is stopping.</exception>
        internal async Task RunSweepAsync(CloudflareR2FileSystemOptions fileSystemOptions, CacheRetentionSchedule schedule, CancellationToken stoppingToken)
        {
            try
            {
                CacheRetentionResult result = await DeleteExpiredObjectsAsync(
                    s3Client,
                    fileSystemOptions.BucketName,
                    GetCachePrefix(fileSystemOptions),
                    DateTime.UtcNow.Subtract(schedule.MaxAge),
                    stoppingToken).ConfigureAwait(false);

                if (result.FailedCount > 0)
                {
                    logger.LogWarning(
                        "{LogPrefix} R2 cache retention cleanup could not delete {FailedCount} of {ExpiredCount} expired objects; they are retried at the next sweep.",
                        LogPrefix,
                        result.FailedCount,
                        result.DeletedCount + result.FailedCount);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Timeouts and cancelled AWS requests surface as OperationCanceledException too: only the host shutdown,
                // signalled by stoppingToken, may end the loop.
                logger.LogWarning(ex, "{LogPrefix} Unable to apply R2 cache retention cleanup.", LogPrefix);
            }
        }

        /// <summary>
        /// Waits for the specified time, in chunks no longer than <see cref="MaximumDelayChunk"/>.
        /// </summary>
        /// <param name="delay">The time to wait; zero or negative returns immediately.</param>
        /// <param name="cancellationToken">The token that ends the wait.</param>
        /// <returns>A task that completes after the delay.</returns>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
        internal static async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            TimeSpan remaining = delay;
            while (remaining > TimeSpan.Zero)
            {
                TimeSpan chunk = remaining < MaximumDelayChunk ? remaining : MaximumDelayChunk;
                await Task.Delay(chunk, cancellationToken).ConfigureAwait(false);
                remaining -= chunk;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>
        /// Deletes every object under <paramref name="cachePrefix"/> last modified before <paramref name="cutoffUtc"/>,
        /// one listing page at a time.
        /// </summary>
        /// <param name="client">The R2 client.</param>
        /// <param name="bucketName">The bucket to clean; nothing is done when it is empty.</param>
        /// <param name="cachePrefix">The normalized cache prefix, without trailing slash.</param>
        /// <param name="cutoffUtc">Objects last modified before this UTC time are deleted.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The number of deleted objects and of objects that R2 could not delete.</returns>
        internal static async Task<CacheRetentionResult> DeleteExpiredObjectsAsync(
            IAmazonS3 client,
            string bucketName,
            string cachePrefix,
            DateTime cutoffUtc,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(bucketName) || string.IsNullOrWhiteSpace(cachePrefix))
            {
                return default;
            }

            var listRequest = new ListObjectsRequest
            {
                BucketName = bucketName,
                Prefix = $"{cachePrefix.TrimEnd('/')}/"
            };

            int deleted = 0;
            int failed = 0;
            ListObjectsResponse listResponse;
            do
            {
                listResponse = await client.ListObjectsAsync(listRequest, cancellationToken).ConfigureAwait(false);
                List<S3Object> objects = listResponse.S3Objects ?? [];

                // A listing page holds at most 1000 keys, the DeleteObjects limit, so each page needs at most one request
                // and only the keys of the current page are kept in memory.
                foreach (KeyVersion[] batch in objects
                    .Where(o => o.LastModified < cutoffUtc)
                    .Select(o => new KeyVersion { Key = o.Key })
                    .Chunk(CloudflareR2FileSystem.MaxKeysPerDeleteRequest))
                {
                    var deleteRequest = new DeleteObjectsRequest
                    {
                        BucketName = bucketName,
                        Objects = [.. batch],
                        Quiet = true
                    };

                    DeleteObjectsResponse deleteResponse = await client.DeleteObjectsAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
                    int batchFailures = deleteResponse?.DeleteErrors?.Count ?? 0;
                    failed += batchFailures;
                    deleted += batch.Length - batchFailures;
                }

                // The marker is the last key of the page: deleting keys of the page does not change the next page.
                listRequest.Marker = listResponse.NextMarker ?? objects.LastOrDefault()?.Key;
            } while (listResponse.IsTruncated == true && !string.IsNullOrEmpty(listRequest.Marker));

            return new CacheRetentionResult(deleted, failed);
        }

        /// <summary>
        /// Determines whether the current server is responsible for scheduled work.
        /// </summary>
        /// <param name="role">The current Umbraco server role.</param>
        /// <returns><see langword="true"/> for a single server or the scheduling publisher; otherwise, <see langword="false"/>.</returns>
        internal static bool IsSchedulingServer(ServerRole role) =>
            role is ServerRole.Single or ServerRole.SchedulingPublisher;

        /// <summary>
        /// Resolves the R2 key prefix that holds the transformed and mirrored cache objects.
        /// </summary>
        /// <param name="fileSystemOptions">The media filesystem options.</param>
        /// <returns>The normalized cache prefix.</returns>
        internal static string GetCachePrefix(CloudflareR2FileSystemOptions fileSystemOptions) =>
            CloudflareR2FileSystemOptions.NormalizeBucketPrefix(fileSystemOptions.CacheBucketPrefix, CloudflareR2FileSystemOptions.DefaultCacheBucketPrefix);

        /// <summary>
        /// Gets the retention settings of the media filesystem, falling back to the defaults when the section is missing.
        /// </summary>
        /// <returns>The retention settings.</returns>
        private CloudflareR2CacheRetentionOptions GetRetentionOptions() =>
            options.Get(CloudflareR2FileSystemOptions.MediaFileSystemName).CacheRetention ?? new CloudflareR2CacheRetentionOptions();

        /// <summary>
        /// Effective cleanup schedule derived from the normal-mode or test-mode retention settings.
        /// </summary>
        /// <param name="Enabled">Whether cleanup runs.</param>
        /// <param name="MaxAge">The age after which cache objects are deleted.</param>
        /// <param name="SweepInterval">The interval between two sweeps.</param>
        internal readonly record struct CacheRetentionSchedule(bool Enabled, TimeSpan MaxAge, TimeSpan SweepInterval)
        {
            /// <summary>
            /// Builds the schedule; test mode, when enabled, overrides the normal-mode settings.
            /// Non-positive values fall back to the documented defaults.
            /// </summary>
            /// <param name="retention">The configured retention settings; null uses the defaults.</param>
            /// <returns>The effective schedule.</returns>
            internal static CacheRetentionSchedule From(CloudflareR2CacheRetentionOptions? retention)
            {
                var defaults = new CloudflareR2CacheRetentionOptions();
                retention ??= defaults;

                if (retention.TestModeEnable)
                {
                    return new CacheRetentionSchedule(
                        true,
                        TimeSpan.FromMinutes(retention.TestModeMaxAgeMinutes > 0 ? retention.TestModeMaxAgeMinutes : defaults.TestModeMaxAgeMinutes),
                        TimeSpan.FromSeconds(retention.TestModeSweepSeconds > 0 ? retention.TestModeSweepSeconds : defaults.TestModeSweepSeconds));
                }

                return new CacheRetentionSchedule(
                    retention.Enabled,
                    TimeSpan.FromDays(retention.NumberOfDays > 0 ? retention.NumberOfDays : defaults.NumberOfDays),
                    TimeSpan.FromHours(retention.SweepIntervalHours > 0 ? retention.SweepIntervalHours : defaults.SweepIntervalHours));
            }
        }

        /// <summary>
        /// Outcome of a cleanup sweep.
        /// </summary>
        /// <param name="DeletedCount">The number of expired objects deleted.</param>
        /// <param name="FailedCount">The number of expired objects that R2 reported as not deleted.</param>
        internal readonly record struct CacheRetentionResult(int DeletedCount, int FailedCount);
    }
}
