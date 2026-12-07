using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Services;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Sync;
using Xunit;
using CacheRetentionResult = AF.Umbraco.Cloudflare.R2.Media.Storage.Services.CloudflareR2CacheRetentionHostedService.CacheRetentionResult;
using Schedule = AF.Umbraco.Cloudflare.R2.Media.Storage.Services.CloudflareR2CacheRetentionHostedService.CacheRetentionSchedule;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies the background cleanup of the R2 cache prefix.
/// </summary>
public sealed class CloudflareR2CacheRetentionHostedServiceTests
{
    private static readonly DateTime Cutoff = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Verifies that only objects older than the cutoff are deleted, listing the cache prefix once per page.
    /// </summary>
    [Fact]
    public async Task DeleteExpiredObjectsAsync_DeletesOnlyExpiredObjectsUnderPrefix()
    {
        using var s3Client = new TestAmazonS3Client
        {
            ListHandler = (request, _) => Task.FromResult(request.Marker == null
                ? new ListObjectsResponse
                {
                    S3Objects = [CreateObject("cache/old.png", Cutoff.AddDays(-1)), CreateObject("cache/new.png", Cutoff.AddDays(1))],
                    IsTruncated = true,
                    NextMarker = "cache/new.png"
                }
                : new ListObjectsResponse
                {
                    S3Objects = [CreateObject("cache/older.png", Cutoff.AddDays(-30))],
                    IsTruncated = false
                })
        };

        CacheRetentionResult result = await CloudflareR2CacheRetentionHostedService.DeleteExpiredObjectsAsync(
            s3Client, "test-bucket", "cache", Cutoff, CancellationToken.None);

        Assert.Equal(new CacheRetentionResult(2, 0), result);
        Assert.Equal(["cache/", "cache/"], s3Client.ListPrefixes);
        Assert.Equal([["cache/old.png"], ["cache/older.png"]], s3Client.DeleteObjectsBatches);
    }

    /// <summary>
    /// Verifies that deletions are split into batches of at most 1000 keys, the S3 API limit.
    /// </summary>
    [Fact]
    public async Task DeleteExpiredObjectsAsync_SplitsDeletesIntoApiSizedBatches()
    {
        using var s3Client = new TestAmazonS3Client
        {
            ListHandler = (_, _) => Task.FromResult(new ListObjectsResponse
            {
                S3Objects = [.. Enumerable.Range(0, 2500).Select(i => CreateObject($"cache/{i}.png", Cutoff.AddDays(-1)))],
                IsTruncated = false
            })
        };

        await CloudflareR2CacheRetentionHostedService.DeleteExpiredObjectsAsync(
            s3Client, "test-bucket", "cache", Cutoff, CancellationToken.None);

        Assert.Equal([1000, 1000, 500], s3Client.DeleteObjectsBatches.Select(b => b.Length));
    }

    /// <summary>
    /// Verifies that nothing is listed or deleted when no bucket is configured.
    /// </summary>
    [Fact]
    public async Task DeleteExpiredObjectsAsync_MissingBucket_DoesNothing()
    {
        using var s3Client = new TestAmazonS3Client();

        CacheRetentionResult result = await CloudflareR2CacheRetentionHostedService.DeleteExpiredObjectsAsync(
            s3Client, string.Empty, "cache", Cutoff, CancellationToken.None);

        Assert.Equal(default, result);
        Assert.Equal(0, s3Client.ListRequestCount);
    }

    /// <summary>
    /// Verifies that only the single server or the scheduling publisher runs the cleanup.
    /// </summary>
    /// <param name="role">The current server role.</param>
    /// <param name="expected">Whether the cleanup runs.</param>
    [Theory]
    [InlineData(ServerRole.Single, true)]
    [InlineData(ServerRole.SchedulingPublisher, true)]
    [InlineData(ServerRole.Subscriber, false)]
    [InlineData(ServerRole.Unknown, false)]
    public void IsSchedulingServer_RunsOnlyOnSchedulingRoles(ServerRole role, bool expected) =>
        Assert.Equal(expected, CloudflareR2CacheRetentionHostedService.IsSchedulingServer(role));

    /// <summary>
    /// Verifies the normal-mode schedule, including the configurable sweep interval.
    /// </summary>
    [Fact]
    public void Schedule_NormalMode_UsesConfiguredValues()
    {
        Schedule schedule = Schedule.From(new CloudflareR2CacheRetentionOptions
        {
            Enabled = true,
            NumberOfDays = 30,
            SweepIntervalHours = 6
        });

        Assert.Equal(new Schedule(true, TimeSpan.FromDays(30), TimeSpan.FromHours(6)), schedule);
    }

    /// <summary>
    /// Verifies the documented defaults: cleanup enabled, 90 days, 12-hour sweeps.
    /// </summary>
    [Fact]
    public void Schedule_Defaults_MatchDocumentation()
    {
        Assert.Equal(
            new Schedule(true, TimeSpan.FromDays(90), TimeSpan.FromHours(12)),
            Schedule.From(new CloudflareR2CacheRetentionOptions()));
    }

    /// <summary>
    /// Verifies that test mode overrides a disabled normal mode with its own short values.
    /// </summary>
    [Fact]
    public void Schedule_TestMode_OverridesNormalMode()
    {
        Schedule schedule = Schedule.From(new CloudflareR2CacheRetentionOptions
        {
            Enabled = false,
            TestModeEnable = true,
            TestModeMaxAgeMinutes = 5,
            TestModeSweepSeconds = 20
        });

        Assert.Equal(new Schedule(true, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(20)), schedule);
    }

    /// <summary>
    /// Verifies that the cleanup prefix follows the configured cache prefix.
    /// </summary>
    [Fact]
    public void GetCachePrefix_UsesConfiguredPrefix()
    {
        var options = new CloudflareR2FileSystemOptions { CacheBucketPrefix = "/Site-A/Cache/" };

        Assert.Equal("site-a/cache", CloudflareR2CacheRetentionHostedService.GetCachePrefix(options));
    }

    /// <summary>
    /// Verifies that each listing page is deleted before the next page is requested, so keys are never accumulated.
    /// </summary>
    [Fact]
    public async Task DeleteExpiredObjectsAsync_DeletesEachPageBeforeListingTheNext()
    {
        var calls = new List<string>();
        using var s3Client = new TestAmazonS3Client
        {
            ListHandler = (request, _) =>
            {
                calls.Add($"list:{request.Marker}");
                return Task.FromResult(request.Marker == null
                    ? new ListObjectsResponse { S3Objects = [CreateObject("cache/a.png", Cutoff.AddDays(-1))], IsTruncated = true }
                    : new ListObjectsResponse { S3Objects = [CreateObject("cache/b.png", Cutoff.AddDays(-1))], IsTruncated = false });
            },
            DeleteObjectsHandler = (request, _) =>
            {
                calls.Add($"delete:{string.Join(',', request.Objects.Select(o => o.Key))}");
                return Task.FromResult(new DeleteObjectsResponse());
            }
        };

        await CloudflareR2CacheRetentionHostedService.DeleteExpiredObjectsAsync(
            s3Client, "test-bucket", "cache", Cutoff, CancellationToken.None);

        // Without NextMarker, the last key of the page is the marker of the next page.
        Assert.Equal(["list:", "delete:cache/a.png", "list:cache/a.png", "delete:cache/b.png"], calls);
    }

    /// <summary>
    /// Verifies that keys reported in <c>DeleteErrors</c> are counted as failures, not as deletions.
    /// </summary>
    [Fact]
    public async Task DeleteExpiredObjectsAsync_DeleteErrors_AreCountedAsFailures()
    {
        using var s3Client = new TestAmazonS3Client
        {
            ListHandler = (_, _) => Task.FromResult(new ListObjectsResponse
            {
                S3Objects = [.. Enumerable.Range(0, 3).Select(i => CreateObject($"cache/{i}.png", Cutoff.AddDays(-1)))],
                IsTruncated = false
            }),
            DeleteObjectsHandler = (_, _) => Task.FromResult(new DeleteObjectsResponse
            {
                DeleteErrors = [new DeleteError { Key = "cache/1.png", Code = "InternalError" }]
            })
        };

        CacheRetentionResult result = await CloudflareR2CacheRetentionHostedService.DeleteExpiredObjectsAsync(
            s3Client, "test-bucket", "cache", Cutoff, CancellationToken.None);

        Assert.Equal(new CacheRetentionResult(2, 1), result);
    }

    /// <summary>
    /// Verifies that a timed-out or cancelled AWS request during a sweep is logged and does not end the service.
    /// </summary>
    [Fact]
    public async Task RunSweepAsync_AwsTimeout_IsLoggedAndDoesNotThrow()
    {
        using var s3Client = new TestAmazonS3Client
        {
            ListHandler = (_, _) => Task.FromException<ListObjectsResponse>(new TaskCanceledException("The request timed out."))
        };
        var logger = new TestLogger<CloudflareR2CacheRetentionHostedService>();
        CloudflareR2CacheRetentionHostedService service = CreateService(s3Client, logger);

        await service.RunSweepAsync(R2TestInfrastructure.CreateOptions(), Schedule.From(new CloudflareR2CacheRetentionOptions()), CancellationToken.None);

        TestLogEntry entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<TaskCanceledException>(entry.Exception);
    }

    /// <summary>
    /// Verifies that a cancellation caused by the host shutdown ends the sweep.
    /// </summary>
    [Fact]
    public async Task RunSweepAsync_HostStopping_Throws()
    {
        using var stopping = new CancellationTokenSource();
        using var s3Client = new TestAmazonS3Client
        {
            ListHandler = (_, token) =>
            {
                stopping.Cancel();
                return Task.FromCanceled<ListObjectsResponse>(token);
            }
        };
        CloudflareR2CacheRetentionHostedService service = CreateService(s3Client, new TestLogger<CloudflareR2CacheRetentionHostedService>());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunSweepAsync(
            R2TestInfrastructure.CreateOptions(), Schedule.From(new CloudflareR2CacheRetentionOptions()), stopping.Token));
    }

    /// <summary>
    /// Verifies that keys R2 could not delete are reported as a warning.
    /// </summary>
    [Fact]
    public async Task RunSweepAsync_DeleteErrors_AreLogged()
    {
        using var s3Client = new TestAmazonS3Client
        {
            ListHandler = (_, _) => Task.FromResult(new ListObjectsResponse
            {
                S3Objects = [CreateObject("cache/old.png", DateTime.UtcNow.AddDays(-365))],
                IsTruncated = false
            }),
            DeleteObjectsHandler = (_, _) => Task.FromResult(new DeleteObjectsResponse
            {
                DeleteErrors = [new DeleteError { Key = "cache/old.png", Code = "InternalError" }]
            })
        };
        var logger = new TestLogger<CloudflareR2CacheRetentionHostedService>();
        CloudflareR2CacheRetentionHostedService service = CreateService(s3Client, logger);

        await service.RunSweepAsync(R2TestInfrastructure.CreateOptions(), Schedule.From(new CloudflareR2CacheRetentionOptions()), CancellationToken.None);

        TestLogEntry entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
    }

    /// <summary>
    /// Verifies that the delay chunk stays below the <see cref="Task.Delay(TimeSpan)"/> limit and that the longest
    /// configurable interval is accepted.
    /// </summary>
    [Fact]
    public async Task DelayAsync_LongestInterval_IsAcceptedAndCancellable()
    {
        Assert.True(CloudflareR2CacheRetentionHostedService.MaximumDelayChunk < TimeSpan.FromMilliseconds(uint.MaxValue - 1));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CloudflareR2CacheRetentionHostedService.DelayAsync(TimeSpan.FromHours(8760), cancellation.Token));
    }

    /// <summary>
    /// Verifies that a zero or negative delay completes immediately.
    /// </summary>
    /// <param name="seconds">The delay in seconds.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task DelayAsync_NonPositiveDelay_CompletesImmediately(int seconds)
    {
        Task delay = CloudflareR2CacheRetentionHostedService.DelayAsync(TimeSpan.FromSeconds(seconds), CancellationToken.None);

        Assert.True(delay.IsCompletedSuccessfully);
        await delay;
    }

    private static CloudflareR2CacheRetentionHostedService CreateService(
        TestAmazonS3Client s3Client,
        TestLogger<CloudflareR2CacheRetentionHostedService> logger) =>
        new(new TestOptionsMonitor(R2TestInfrastructure.CreateOptions()), s3Client, new SingleServerRoleAccessor(), logger);

    private sealed class SingleServerRoleAccessor : IServerRoleAccessor
    {
        public ServerRole CurrentServerRole => ServerRole.Single;
    }

    private static S3Object CreateObject(string key, DateTime lastModified) =>
        new() { Key = key, LastModified = lastModified };
}
