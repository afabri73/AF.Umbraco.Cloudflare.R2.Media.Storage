using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies that ImageSharp cache keys are grouped by source media path, so that deleting a media file removes its cache.
/// </summary>
public sealed class CloudflareR2ScopedCacheHashTests
{
    /// <summary>
    /// Verifies that the media virtual path is removed from relative and absolute request paths.
    /// </summary>
    /// <param name="virtualPath">The configured media virtual path.</param>
    /// <param name="value">The ImageSharp cache key input.</param>
    /// <param name="expectedFolder">The expected cache folder.</param>
    [Theory]
    [InlineData("~/media", "/media/2026/Photo.PNG?width=100", "2026/photo.png")]
    [InlineData("~/media", "https://example.com/media/2026/photo.png?width=100", "2026/photo.png")]
    [InlineData("~/assets/files", "/assets/files/2026/photo.png?width=100", "2026/photo.png")]
    [InlineData("~/assets/files", "/media/2026/photo.png?width=100", "media/2026/photo.png")]
    [InlineData("~/media", "/media/2026/My%20Photo.png?width=100", "2026/my%20photo.png")]
    public void Create_UsesSourcePathWithoutMediaRoot(string virtualPath, string value, string expectedFolder)
    {
        CloudflareR2ScopedCacheHash hash = CreateHash(virtualPath);

        string key = hash.Create(value, 12);

        Assert.StartsWith(expectedFolder + "/", key, StringComparison.Ordinal);
        Assert.EndsWith(".png", key, StringComparison.Ordinal);
        Assert.Equal(expectedFolder.Length + 1 + 12 + ".png".Length, key.Length);
    }

    /// <summary>
    /// Verifies that the hash length is raised to at least eight characters and an empty input gets a stable key.
    /// </summary>
    [Fact]
    public void Create_ShortLengthAndEmptyValue_AreNormalized()
    {
        CloudflareR2ScopedCacheHash hash = CreateHash("~/media");

        Assert.Equal("2026/a.png/".Length + 8 + ".png".Length, hash.Create("/media/2026/a.png", 2).Length);
        Assert.Equal("unknown/empty.img", hash.Create(" ", 12));
    }

    /// <summary>
    /// Verifies that deleting a media file lists exactly the cache folder written by the hash, with a custom media path,
    /// custom prefixes and a name with spaces.
    /// </summary>
    [Fact]
    public void DeleteFile_CustomMediaPathAndSpaces_ListsTheFolderOfTheHash()
    {
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        options.VirtualPath = "~/assets/files";
        options.MediaBucketPrefix = "tenant/media";
        options.CacheBucketPrefix = "tenant/cache";
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client, options);
        string cacheKey = CreateHash(options).Create("/assets/files/2026/My Photo.png?width=100", 12);

        fileSystem.DeleteFile("/assets/files/2026/My Photo.png");

        string folder = cacheKey[..(cacheKey.LastIndexOf('/') + 1)];
        Assert.Equal("2026/my%20photo.png/", folder);
        Assert.Contains("tenant/cache/" + folder, s3Client.ListPrefixes);
    }

    private static CloudflareR2ScopedCacheHash CreateHash(string virtualPath)
    {
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        options.VirtualPath = virtualPath;
        return CreateHash(options);
    }

    private static CloudflareR2ScopedCacheHash CreateHash(CloudflareR2FileSystemOptions options) =>
        new(new TestOptionsMonitor(options), new TestUmbracoHostingEnvironment());
}
