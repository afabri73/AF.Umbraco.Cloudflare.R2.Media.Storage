using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Exceptions;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Extensions;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Middlewares;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Providers;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Web;
using SixLabors.ImageSharp.Web.DependencyInjection;
using System.Security.Claims;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies option validation at startup, the optional startup connectivity check, the release of option subscriptions
/// and the absence of personal data in the logs.
/// </summary>
public sealed class CloudflareR2OptionsLifecycleTests
{
    /// <summary>
    /// Verifies that invalid nested cache retention settings fail validation with the qualified member name.
    /// </summary>
    [Fact]
    public void Validation_InvalidNestedCacheRetention_Fails()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["Umbraco:Storage:CloudflareR2:Media:CacheRetention:NumberOfDays"] = "0"
        });

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(() => provider
            .GetRequiredService<IOptionsMonitor<CloudflareR2FileSystemOptions>>()
            .Get(CloudflareR2FileSystemOptions.MediaFileSystemName));

        Assert.Contains("CacheRetention.NumberOfDays", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that invalid settings are reported by the startup validation, before the first request.
    /// </summary>
    [Fact]
    public void ValidateOnStart_InvalidNestedCacheRetention_FailsAtStartup()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["Umbraco:Storage:CloudflareR2:Media:CacheRetention:SweepIntervalHours"] = "9000"
        });

        IStartupValidator validator = provider.GetRequiredService<IStartupValidator>();

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(validator.Validate);
        Assert.Contains("CacheRetention.SweepIntervalHours", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that valid settings pass the startup validation and that the connectivity check is enabled by default.
    /// </summary>
    [Fact]
    public void ValidateOnStart_ValidSettings_Pass()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>());

        provider.GetRequiredService<IStartupValidator>().Validate();

        Assert.True(provider
            .GetRequiredService<IOptionsMonitor<CloudflareR2FileSystemOptions>>()
            .Get(CloudflareR2FileSystemOptions.MediaFileSystemName)
            .StartupConnectivityCheckEnabled);
    }

    /// <summary>
    /// Verifies that a disabled startup connectivity check sends no request to R2 and logs a warning.
    /// </summary>
    [Fact]
    public async Task StartupConnectivityCheck_Disabled_SkipsR2()
    {
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        options.StartupConnectivityCheckEnabled = false;
        using var s3Client = new TestAmazonS3Client();
        var logger = new TestLogger<CloudflareR2StartupConnectivityHostedService>();
        var service = new CloudflareR2StartupConnectivityHostedService(s3Client, new TestOptionsMonitor(options), logger);

        await service.StartAsync(CancellationToken.None);

        Assert.Equal(0, s3Client.ListV2RequestCount);
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);
    }

    /// <summary>
    /// Verifies that the enabled startup connectivity check lists the configured bucket.
    /// </summary>
    [Fact]
    public async Task StartupConnectivityCheck_Enabled_ListsBucket()
    {
        using var s3Client = new TestAmazonS3Client();
        var service = new CloudflareR2StartupConnectivityHostedService(
            s3Client,
            new TestOptionsMonitor(R2TestInfrastructure.CreateOptions()),
            new TestLogger<CloudflareR2StartupConnectivityHostedService>());

        await service.StartAsync(CancellationToken.None);

        Assert.Equal(1, s3Client.ListV2RequestCount);
    }

    /// <summary>
    /// Verifies that the filesystem provider releases its subscription and replaces only filesystems already created.
    /// </summary>
    [Fact]
    public void FileSystemProvider_OptionsChangeAndDispose_ManageSubscription()
    {
        var monitor = new TestOptionsMonitor(R2TestInfrastructure.CreateOptions());
        using var s3Client = new TestAmazonS3Client();
        var provider = new CloudflareR2FileSystemProvider(
            monitor,
            new TestUmbracoHostingEnvironment(),
            NullLoggerFactory.Instance,
            new TestMimeTypeResolver(),
            s3Client,
            new HttpContextAccessor());

        var first = provider.GetFileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName);
        monitor.RaiseChange(R2TestInfrastructure.CreateOptions(), CloudflareR2FileSystemOptions.MediaFileSystemName);
        var replaced = provider.GetFileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName);

        Assert.NotSame(first, replaced);
        Assert.Equal(1, monitor.ActiveSubscriptionCount);

        provider.Dispose();

        Assert.Equal(0, monitor.ActiveSubscriptionCount);
    }

    /// <summary>
    /// Verifies that the ImageSharp provider releases its subscription when disposed.
    /// </summary>
    [Fact]
    public void ImageProvider_Dispose_ReleasesSubscription()
    {
        var monitor = new TestOptionsMonitor(R2TestInfrastructure.CreateOptions());
        using var s3Client = new TestAmazonS3Client();
        using ServiceProvider services = CreateImageSharpServices();
        var provider = new CloudflareR2FileSystemImageProvider(
            monitor,
            new StaticFileSystemProvider(R2TestInfrastructure.CreateFileSystem(s3Client)),
            new TestUmbracoHostingEnvironment(),
            services.GetRequiredService<FormatUtilities>(),
            s3Client);

        Assert.Equal(1, monitor.ActiveSubscriptionCount);

        provider.Dispose();

        Assert.Equal(0, monitor.ActiveSubscriptionCount);
    }

    /// <summary>
    /// Verifies that the R2 image cache follows option changes and releases its subscription when disposed.
    /// </summary>
    [Fact]
    public void ImageCache_OptionsChangeAndDispose_ManageSubscription()
    {
        var monitor = new TestOptionsMonitor(R2TestInfrastructure.CreateOptions());
        using ServiceProvider services = CreateImageSharpServices();
        var connection = Microsoft.Extensions.Options.Options.Create(new CloudflareR2ConnectionOptions
        {
            AccountId = "0123456789abcdef",
            AccessKeyId = "key",
            SecretAccessKey = "secret"
        });
        var cache = new CloudflareR2FileSystemImageCache(monitor, connection, services, NullLogger<CloudflareR2FileSystemImageCache>.Instance);

        CloudflareR2FileSystemOptions changed = R2TestInfrastructure.CreateOptions();
        changed.BucketName = "other-bucket";
        monitor.RaiseChange(changed, CloudflareR2FileSystemOptions.MediaFileSystemName);
        Assert.Equal(1, monitor.ActiveSubscriptionCount);

        cache.Dispose();
        cache.Dispose();

        Assert.Equal(0, monitor.ActiveSubscriptionCount);
    }

    /// <summary>
    /// Verifies that an absolute media URL is reduced to the path relative to the media root.
    /// </summary>
    /// <param name="value">The full path or URL.</param>
    /// <param name="expected">The expected relative path.</param>
    [Theory]
    [InlineData("https://cdn.example.com/media/2026/photo.png", "2026/photo.png")]
    [InlineData("http://localhost:5000/media/2026/photo.png", "2026/photo.png")]
    [InlineData("/media/2026/photo.png", "2026/photo.png")]
    [InlineData("media/2026/photo.png", "2026/photo.png")]
    [InlineData("", "")]
    public void GetRelativePath_AbsoluteUrl_UsesPathOnly(string value, string expected)
    {
        using var s3Client = new TestAmazonS3Client();

        Assert.Equal(expected, R2TestInfrastructure.CreateFileSystem(s3Client).GetRelativePath(value));
    }

    /// <summary>
    /// Verifies that failed uploads and storage operations are logged without user name, user agent or query string.
    /// </summary>
    [Fact]
    public async Task UploadValidationMiddleware_Logs_ContainNoPersonalData()
    {
        var logger = new TestLogger<CloudflareR2UploadValidationExceptionMiddleware>();
        var middleware = new CloudflareR2UploadValidationExceptionMiddleware(logger);

        foreach (Exception failure in new Exception[]
        {
            new CloudflareR2UserAlertException("Upload failed.", new IOException("disk")),
            new InvalidOperationException("Invalid image.", new UnknownImageFormatException("unknown"))
        })
        {
            var context = new DefaultHttpContext();
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = "/umbraco/management/api/v1/media";
            context.Request.QueryString = new QueryString("?token=secret-token");
            context.Request.Headers.UserAgent = "PrivateBrowser/1.0";
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "jane.doe@example.com")], "test"));
            context.Response.Body = new MemoryStream();

            await middleware.InvokeAsync(context, _ => throw failure);
        }

        Assert.Equal(2, logger.Entries.Count);
        Assert.All(logger.Entries, entry =>
        {
            string properties = string.Join(";", entry.Properties.Select(p => $"{p.Key}={p.Value}"));
            Assert.DoesNotContain("jane.doe", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("PrivateBrowser", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-token", entry.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("jane.doe", properties, StringComparison.Ordinal);
            Assert.DoesNotContain("PrivateBrowser", properties, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-token", properties, StringComparison.Ordinal);
        });
    }

    private static ServiceProvider CreateImageSharpServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.AspNetCore.Hosting.IWebHostEnvironment, TestWebHostEnvironment>();
        services.AddImageSharp();
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildServiceProvider(IDictionary<string, string?> settings)
    {
        var allSettings = new Dictionary<string, string?>
        {
            ["CloudflareR2:AccountId"] = "0123456789abcdef",
            ["CloudflareR2:AccessKeyId"] = "key",
            ["CloudflareR2:SecretAccessKey"] = "secret",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket"
        };
        foreach (KeyValuePair<string, string?> setting in settings)
        {
            allSettings[setting.Key] = setting.Value;
        }

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(allSettings).Build();
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging();
        services.AddUmbracoBuilderProxy().AddCloudflareR2FileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName, "~/media");

        return services.BuildServiceProvider();
    }
}
