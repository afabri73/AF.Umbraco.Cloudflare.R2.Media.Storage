using AF.Umbraco.Cloudflare.R2.Media.Storage.Composers;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Extensions;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using Amazon.S3;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Reflection;
using Umbraco.Cms.Core.DependencyInjection;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies that the R2 connection settings are read from the dedicated root <c>CloudflareR2</c> section,
/// separate from the media filesystem settings in <c>Umbraco:Storage:CloudflareR2:Media</c>.
/// </summary>
public sealed class CloudflareR2ConnectionConfigurationTests
{
    private const string AccountId = "0123456789abcdef";

    [Fact]
    public void AddCloudflareR2FileSystem_BindsConnectionAndFileSystemSectionsSeparately()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["CloudflareR2:AccountId"] = AccountId,
            ["CloudflareR2:AccessKeyId"] = "key",
            ["CloudflareR2:SecretAccessKey"] = "secret",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket",
            ["Umbraco:Storage:CloudflareR2:Media:MediaBucketPrefix"] = "tenant-a/media"
        }, services => services.AddUmbracoBuilderProxy().AddCloudflareR2FileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName, "~/media"));

        CloudflareR2ConnectionOptions connection = provider.GetRequiredService<IOptions<CloudflareR2ConnectionOptions>>().Value;
        CloudflareR2FileSystemOptions fileSystem = provider
            .GetRequiredService<IOptionsMonitor<CloudflareR2FileSystemOptions>>()
            .Get(CloudflareR2FileSystemOptions.MediaFileSystemName);

        Assert.Equal(AccountId, connection.AccountId);
        Assert.Equal("key", connection.AccessKeyId);
        Assert.Equal("secret", connection.SecretAccessKey);
        Assert.Equal("media-bucket", fileSystem.BucketName);
        Assert.Equal("tenant-a/media", fileSystem.MediaBucketPrefix);
    }

    [Fact]
    public void AddCloudflareR2FileSystem_CredentialsOnlyInFileSystemSection_FailValidation()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["Umbraco:Storage:CloudflareR2:Media:AccountId"] = AccountId,
            ["Umbraco:Storage:CloudflareR2:Media:AccessKeyId"] = "key",
            ["Umbraco:Storage:CloudflareR2:Media:SecretAccessKey"] = "secret",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket"
        }, services => services.AddUmbracoBuilderProxy().AddCloudflareR2FileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName, "~/media"));

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<CloudflareR2ConnectionOptions>>().Value);

        Assert.Contains(nameof(CloudflareR2ConnectionOptions.AccessKeyId), exception.Message);
        Assert.Contains(nameof(CloudflareR2ConnectionOptions.SecretAccessKey), exception.Message);
    }

    [Fact]
    public void AddCloudflareR2FileSystem_NoAccountIdAndNoEndpoint_FailsValidation()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["CloudflareR2:AccessKeyId"] = "key",
            ["CloudflareR2:SecretAccessKey"] = "secret",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket"
        }, services => services.AddUmbracoBuilderProxy().AddCloudflareR2FileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName, "~/media"));

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<CloudflareR2ConnectionOptions>>().Value);

        Assert.Contains(nameof(CloudflareR2ConnectionOptions.AccountId), exception.Message);
    }

    [Fact]
    public void Composer_EuJurisdiction_RegistersKeyedClientBoundToEuEndpoint()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["CloudflareR2:AccountId"] = AccountId,
            ["CloudflareR2:AccessKeyId"] = "key",
            ["CloudflareR2:SecretAccessKey"] = "secret",
            ["CloudflareR2:Jurisdiction"] = "eu",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket"
        }, services => new CloudflareR2Composer().Compose(services.AddUmbracoBuilderProxy()));

        IAmazonS3 client = provider.GetRequiredKeyedService<IAmazonS3>(CloudflareR2ClientFactory.ServiceKey);

        Assert.Equal($"https://{AccountId}.eu.r2.cloudflarestorage.com", client.Config.ServiceURL.TrimEnd('/'));
    }

    [Fact]
    public void AddCloudflareR2FileSystem_UnsupportedJurisdiction_FailsValidation()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["CloudflareR2:AccountId"] = AccountId,
            ["CloudflareR2:AccessKeyId"] = "key",
            ["CloudflareR2:SecretAccessKey"] = "secret",
            ["CloudflareR2:Jurisdiction"] = "us",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket"
        }, services => services.AddUmbracoBuilderProxy().AddCloudflareR2FileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName, "~/media"));

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<CloudflareR2ConnectionOptions>>().Value);

        Assert.Contains(nameof(CloudflareR2ConnectionOptions.Jurisdiction), exception.Message);
    }

    [Fact]
    public void Composer_EndpointWithoutAccountId_RegistersKeyedClientBoundToEndpoint()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["CloudflareR2:Endpoint"] = $"https://{AccountId}.eu.r2.cloudflarestorage.com",
            ["CloudflareR2:AccessKeyId"] = "key",
            ["CloudflareR2:SecretAccessKey"] = "secret",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket"
        }, services => new CloudflareR2Composer().Compose(services.AddUmbracoBuilderProxy()));

        IAmazonS3 client = provider.GetRequiredKeyedService<IAmazonS3>(CloudflareR2ClientFactory.ServiceKey);

        Assert.Equal($"https://{AccountId}.eu.r2.cloudflarestorage.com", client.Config.ServiceURL.TrimEnd('/'));
    }

    [Fact]
    public void AddCloudflareR2FileSystem_InsecureEndpoint_FailsValidation()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["CloudflareR2:Endpoint"] = $"http://{AccountId}.eu.r2.cloudflarestorage.com",
            ["CloudflareR2:AccessKeyId"] = "key",
            ["CloudflareR2:SecretAccessKey"] = "secret",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket"
        }, services => services.AddUmbracoBuilderProxy().AddCloudflareR2FileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName, "~/media"));

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<CloudflareR2ConnectionOptions>>().Value);

        Assert.Contains(nameof(CloudflareR2ConnectionOptions.Endpoint), exception.Message);
    }

    [Fact]
    public void Composer_RegistersKeyedClientBoundToRootSectionAccount()
    {
        using ServiceProvider provider = BuildServiceProvider(new Dictionary<string, string?>
        {
            ["CloudflareR2:AccountId"] = AccountId,
            ["CloudflareR2:AccessKeyId"] = "key",
            ["CloudflareR2:SecretAccessKey"] = "secret",
            ["Umbraco:Storage:CloudflareR2:Media:BucketName"] = "media-bucket"
        }, services => new CloudflareR2Composer().Compose(services.AddUmbracoBuilderProxy()));

        IAmazonS3 client = provider.GetRequiredKeyedService<IAmazonS3>(CloudflareR2ClientFactory.ServiceKey);

        Assert.Equal($"https://{AccountId}.r2.cloudflarestorage.com", client.Config.ServiceURL.TrimEnd('/'));
        Assert.Equal(CloudflareR2ClientFactory.AuthenticationRegion, client.Config.AuthenticationRegion);
        Assert.Null(provider.GetService<IAmazonS3>());
    }

    private static ServiceProvider BuildServiceProvider(
        IDictionary<string, string?> settings,
        Action<IServiceCollection> configure)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging();
        configure(services);

        return services.BuildServiceProvider();
    }
}

/// <summary>
/// Creates an <see cref="IUmbracoBuilder"/> that exposes only <see cref="IUmbracoBuilder.Services"/>,
/// which is the only member used by the package registration code. Any other member throws.
/// </summary>
internal static class UmbracoBuilderProxy
{
    public static IUmbracoBuilder AddUmbracoBuilderProxy(this IServiceCollection services)
    {
        IUmbracoBuilder builder = DispatchProxy.Create<IUmbracoBuilder, ServicesOnlyUmbracoBuilder>();
        ((ServicesOnlyUmbracoBuilder)(object)builder).Services = services;
        return builder;
    }

    /// <summary>
    /// Dispatch proxy that answers the <c>Services</c> getter and rejects every other call.
    /// </summary>
    public class ServicesOnlyUmbracoBuilder : DispatchProxy
    {
        internal IServiceCollection Services { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_" + nameof(IUmbracoBuilder.Services))
            {
                return Services;
            }

            throw new NotSupportedException($"{targetMethod?.Name} is not available on the test Umbraco builder.");
        }
    }
}
