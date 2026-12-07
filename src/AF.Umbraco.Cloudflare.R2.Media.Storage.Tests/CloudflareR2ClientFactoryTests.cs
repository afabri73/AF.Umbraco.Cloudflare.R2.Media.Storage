using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using Amazon.Runtime;
using Amazon.S3;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies the AWS SDK client configuration used to reach the Cloudflare R2 endpoint.
/// </summary>
public sealed class CloudflareR2ClientFactoryTests
{
    [Fact]
    public void BuildServiceUrl_UsesAccountLevelR2Endpoint()
    {
        Assert.Equal(
            "https://0123456789abcdef.r2.cloudflarestorage.com",
            CloudflareR2FileSystemOptions.BuildServiceUrl(" 0123456789abcdef "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildServiceUrl_MissingAccountId_Throws(string? accountId)
    {
        Assert.Throws<ArgumentException>(() => CloudflareR2FileSystemOptions.BuildServiceUrl(accountId!));
    }

    [Theory]
    [InlineData(null, "https://0123456789abcdef.r2.cloudflarestorage.com")]
    [InlineData("", "https://0123456789abcdef.r2.cloudflarestorage.com")]
    [InlineData("default", "https://0123456789abcdef.r2.cloudflarestorage.com")]
    [InlineData("eu", "https://0123456789abcdef.eu.r2.cloudflarestorage.com")]
    [InlineData(" EU ", "https://0123456789abcdef.eu.r2.cloudflarestorage.com")]
    [InlineData("fedramp", "https://0123456789abcdef.fedramp.r2.cloudflarestorage.com")]
    public void BuildServiceUrl_Jurisdiction_UsesMatchingEndpoint(string? jurisdiction, string expectedUrl)
    {
        Assert.Equal(expectedUrl, CloudflareR2FileSystemOptions.BuildServiceUrl("0123456789abcdef", jurisdiction!));
    }

    [Fact]
    public void BuildServiceUrl_UnsupportedJurisdiction_Throws()
    {
        Assert.Throws<ArgumentException>(() => CloudflareR2FileSystemOptions.BuildServiceUrl("0123456789abcdef", "us"));
    }

    [Fact]
    public void CreateClient_EuJurisdiction_ReturnsClientBoundToEuEndpoint()
    {
        var options = new CloudflareR2ConnectionOptions
        {
            AccountId = "0123456789abcdef",
            AccessKeyId = "key",
            SecretAccessKey = "secret",
            Jurisdiction = "eu"
        };

        using AmazonS3Client client = CloudflareR2ClientFactory.CreateClient(options);

        Assert.Equal("https://0123456789abcdef.eu.r2.cloudflarestorage.com", client.Config.ServiceURL.TrimEnd('/'));
        Assert.Equal("auto", client.Config.AuthenticationRegion);
    }

    [Fact]
    public void CreateClient_Endpoint_TakesPrecedenceOverAccountAndJurisdiction()
    {
        var options = new CloudflareR2ConnectionOptions
        {
            AccountId = "ignored",
            Jurisdiction = "fedramp",
            Endpoint = "https://0123456789abcdef.eu.r2.cloudflarestorage.com/",
            AccessKeyId = "key",
            SecretAccessKey = "secret"
        };

        using AmazonS3Client client = CloudflareR2ClientFactory.CreateClient(options);

        Assert.Equal("https://0123456789abcdef.eu.r2.cloudflarestorage.com", client.Config.ServiceURL.TrimEnd('/'));
    }

    [Theory]
    [InlineData("http://0123456789abcdef.eu.r2.cloudflarestorage.com")]
    [InlineData("0123456789abcdef.eu.r2.cloudflarestorage.com")]
    public void CreateClient_InvalidEndpoint_Throws(string endpoint)
    {
        var options = new CloudflareR2ConnectionOptions
        {
            Endpoint = endpoint,
            AccessKeyId = "key",
            SecretAccessKey = "secret"
        };

        Assert.Throws<ArgumentException>(() => CloudflareR2ClientFactory.CreateClient(options));
    }

    [Fact]
    public void CreateConfig_AppliesR2CompatibilitySettings()
    {
        AmazonS3Config config = CloudflareR2ClientFactory.CreateConfig("0123456789abcdef");

        Assert.Equal("https://0123456789abcdef.r2.cloudflarestorage.com", config.ServiceURL.TrimEnd('/'));
        Assert.Equal("auto", config.AuthenticationRegion);
        Assert.True(config.ForcePathStyle);
        Assert.Equal(RequestChecksumCalculation.WHEN_REQUIRED, config.RequestChecksumCalculation);
        Assert.Equal(ResponseChecksumValidation.WHEN_REQUIRED, config.ResponseChecksumValidation);
    }

    [Theory]
    [InlineData("", "secret")]
    [InlineData("key", "")]
    public void CreateClient_MissingCredentials_Throws(string accessKeyId, string secretAccessKey)
    {
        var options = new CloudflareR2ConnectionOptions
        {
            AccountId = "0123456789abcdef",
            AccessKeyId = accessKeyId,
            SecretAccessKey = secretAccessKey
        };

        Assert.Throws<ArgumentException>(() => CloudflareR2ClientFactory.CreateClient(options));
    }

    [Fact]
    public void CreateClient_ValidOptions_ReturnsClientBoundToR2Endpoint()
    {
        var options = new CloudflareR2ConnectionOptions
        {
            AccountId = "0123456789abcdef",
            AccessKeyId = "key",
            SecretAccessKey = "secret"
        };

        using AmazonS3Client client = CloudflareR2ClientFactory.CreateClient(options);

        Assert.Equal("https://0123456789abcdef.r2.cloudflarestorage.com", client.Config.ServiceURL.TrimEnd('/'));
        Assert.Equal("auto", client.Config.AuthenticationRegion);
    }
}
