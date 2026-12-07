using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using System.Reflection;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies that R2 bucket prefixes stay separate from public Umbraco media URLs.
/// </summary>
public sealed class CloudflareR2FileSystemBucketPrefixTests
{
    [Theory]
    [InlineData("", "media")]
    [InlineData("   ", "media")]
    [InlineData("/Tenant-A/Media/", "tenant-a/media")]
    [InlineData(@"Tenant-A\Media", "tenant-a/media")]
    public void MediaBucketPrefix_NormalizesConfiguredValue(string configuredPrefix, string expectedPrefix)
    {
        var options = new CloudflareR2FileSystemOptions { MediaBucketPrefix = configuredPrefix };

        Assert.Equal(expectedPrefix, options.MediaBucketPrefix);
    }

    [Theory]
    [InlineData("", "cache")]
    [InlineData("   ", "cache")]
    [InlineData("/Tenant-A/Cache/", "tenant-a/cache")]
    [InlineData(@"Tenant-A\Cache", "tenant-a/cache")]
    public void CacheBucketPrefix_NormalizesConfiguredValue(string configuredPrefix, string expectedPrefix)
    {
        var options = new CloudflareR2FileSystemOptions { CacheBucketPrefix = configuredPrefix };

        Assert.Equal(expectedPrefix, options.CacheBucketPrefix);
    }

    [Fact]
    public void GetUrl_CustomMediaBucketPrefix_UsesUmbracoMediaPath()
    {
        CloudflareR2FileSystem fileSystem = CreateFileSystem(mediaBucketPrefix: "tenant-a/media");

        Assert.Equal("tenant-a/media/example.jpg", fileSystem.ResolveBucketPath("/media/example.jpg"));
        Assert.Equal("/media/example.jpg", fileSystem.GetUrl("/media/example.jpg"));
    }

    [Fact]
    public void ResolveBucketPath_DoesNotTreatSiblingPrefixAsDuplicate()
    {
        CloudflareR2FileSystem fileSystem = CreateFileSystem(mediaBucketPrefix: "media");

        Assert.Equal("media/media-assets/example.jpg", fileSystem.ResolveBucketPath("media-assets/example.jpg"));
        Assert.Equal("media/media-assets/example.jpg", fileSystem.ResolveBucketPath("/media-assets/example.jpg"));
    }

    [Fact]
    public void BuildMirroredCacheKey_CustomPrefixes_UsesConfiguredCacheBucketPrefix()
    {
        CloudflareR2FileSystem fileSystem = CreateFileSystem(
            mediaBucketPrefix: "tenant-a/media",
            cacheBucketPrefix: "tenant-a/cache");

        MethodInfo method = typeof(CloudflareR2FileSystem).GetMethod("BuildMirroredCacheKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
        string cacheKey = (string)method.Invoke(fileSystem, ["tenant-a/media/example.jpg"])!;

        Assert.Equal("tenant-a/cache/example.jpg", cacheKey);
    }

    private static CloudflareR2FileSystem CreateFileSystem(string mediaBucketPrefix, string cacheBucketPrefix = "cache")
    {
        var options = new CloudflareR2FileSystemOptions
        {
            BucketName = "test-bucket",
            VirtualPath = "~/media",
            MediaBucketPrefix = mediaBucketPrefix,
            CacheBucketPrefix = cacheBucketPrefix
        };

        return R2TestInfrastructure.CreateFileSystem(new TestAmazonS3Client(), options);
    }
}
