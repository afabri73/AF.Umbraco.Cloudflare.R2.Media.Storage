using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using AF.Umbraco.Cloudflare.R2.Media.Storage.Options;
using Amazon.S3.Model;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies upload buffering, multipart uploads, read buffering, mirrored cache, cache cleanup prefixes and key decoding.
/// </summary>
public sealed class CloudflareR2FileSystemStorageBehaviorTests
{
    private const int OneMegabyte = 1024 * 1024;

    /// <summary>
    /// Verifies that a seekable upload stream is sent to R2 as-is, without an intermediate copy.
    /// </summary>
    [Fact]
    public void AddFile_SeekableStream_UploadsWithoutCopy()
    {
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client);
        using var content = new MemoryStream([1, 2, 3, 4]);

        fileSystem.AddFile("/media/file.bin", content, true);

        PutObjectRequest put = Assert.Single(s3Client.PutRequests);
        Assert.Same(content, put.InputStream);
        Assert.Equal([1, 2, 3, 4], Assert.Single(s3Client.PutContents));
    }

    /// <summary>
    /// Verifies that a non-seekable upload stream is buffered and uploaded with its complete content.
    /// </summary>
    [Fact]
    public void AddFile_NonSeekableStream_UploadsBufferedContent()
    {
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client);
        using var content = new NonSeekableStream([5, 6, 7]);

        fileSystem.AddFile("/media/file.bin", content, true);

        Assert.Equal([5, 6, 7], Assert.Single(s3Client.PutContents));
    }

    /// <summary>
    /// Verifies that content at least as large as the configured threshold uses the multipart upload API.
    /// </summary>
    [Fact]
    public void AddFile_ContentAboveMultipartThreshold_UsesMultipartUpload()
    {
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        options.MultipartUploadThresholdMegabytes = 5;
        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client, options);
        using var content = new MemoryStream(new byte[(6 * OneMegabyte) + 10]);

        fileSystem.AddFile("/media/video.bin", content, true);

        Assert.Empty(s3Client.PutRequests);
        InitiateMultipartUploadRequest initiate = Assert.Single(s3Client.InitiateMultipartRequests);
        Assert.Equal("media/video.bin", initiate.Key);
        Assert.Equal(content.Length, s3Client.UploadedPartSizes.Sum());
        Assert.Equal(1, s3Client.CompleteMultipartRequestCount);
    }

    /// <summary>
    /// Verifies that content below the multipart threshold uses a single upload request.
    /// </summary>
    [Fact]
    public void AddFile_ContentBelowMultipartThreshold_UsesSingleRequest()
    {
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        options.MultipartUploadThresholdMegabytes = 5;
        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client, options);
        using var content = new MemoryStream(new byte[OneMegabyte]);

        fileSystem.AddFile("/media/small.bin", content, true);

        Assert.Single(s3Client.PutRequests);
        Assert.Empty(s3Client.InitiateMultipartRequests);
    }

    /// <summary>
    /// Verifies that opened objects stay in memory below the threshold and move to a temporary file above it.
    /// </summary>
    /// <param name="thresholdMegabytes">The configured memory threshold.</param>
    /// <param name="expectFileBuffer">Whether a temporary file buffer is expected.</param>
    [Theory]
    [InlineData(16, false)]
    [InlineData(0, true)]
    public void OpenFile_BuffersByConfiguredThreshold(int thresholdMegabytes, bool expectFileBuffer)
    {
        byte[] payload = [.. Enumerable.Range(0, 300).Select(i => (byte)i)];
        using var s3Client = new TestAmazonS3Client
        {
            ObjectHandler = (_, _) => Task.FromResult(new GetObjectResponse
            {
                ResponseStream = new NonSeekableStream(payload),
                ContentLength = payload.Length
            })
        };
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        options.MemoryBufferThresholdMegabytes = thresholdMegabytes;
        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client, options);

        using Stream stream = fileSystem.OpenFile("/media/file.bin");

        Assert.True(stream.CanSeek);
        Assert.Equal(expectFileBuffer, stream is FileStream);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        Assert.Equal(payload, copy.ToArray());
    }

    /// <summary>
    /// Verifies that a stream of unknown length moves from memory to a temporary file once it exceeds the threshold.
    /// </summary>
    [Fact]
    public void BufferToSeekableStream_UnknownLengthAboveThreshold_SpillsToTemporaryFile()
    {
        byte[] payload = [.. Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251))];
        using var source = new NonSeekableStream(payload);

        using Stream buffer = CloudflareR2FileSystem.BufferToSeekableStream(source, null, 1000);

        string path = Assert.IsType<FileStream>(buffer).Name;
        using var copy = new MemoryStream();
        buffer.CopyTo(copy);
        Assert.Equal(payload, copy.ToArray());
        buffer.Dispose();
        Assert.False(File.Exists(path));
    }

    /// <summary>
    /// Verifies that the mirrored image copy is written only when it is enabled, and is disabled by default.
    /// </summary>
    /// <param name="enabled">Whether the mirrored cache is enabled; null keeps the default.</param>
    /// <param name="expectedUploads">The expected number of uploads for one image.</param>
    [Theory]
    [InlineData(null, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void AddFile_Image_WritesMirroredCopyOnlyWhenEnabled(bool? enabled, int expectedUploads)
    {
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        if (enabled.HasValue)
        {
            options.MirroredCacheEnabled = enabled.Value;
        }

        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client, options);
        using var image = new MemoryStream(CreatePngHeader());

        fileSystem.AddFile("/media/photo.png", image, true);

        Assert.Equal(expectedUploads, s3Client.PutRequests.Count);
        if (expectedUploads == 2)
        {
            Assert.Equal("cache/photo.png", s3Client.PutRequests[1].Key);
        }
    }

    /// <summary>
    /// Verifies that deleting a media file cleans transformed cache entries only under the configured cache prefix.
    /// </summary>
    [Fact]
    public void DeleteFile_CustomCachePrefix_ListsOnlyUnderConfiguredPrefix()
    {
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        options.CacheBucketPrefix = "site-a/cache";
        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client, options);

        fileSystem.DeleteFile("/media/2026/photo.png");

        Assert.NotEmpty(s3Client.ListPrefixes);
        Assert.All(s3Client.ListPrefixes, prefix => Assert.StartsWith("site-a/cache/", prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Verifies that a plus sign in a media path is kept, while percent-encoded characters are decoded.
    /// </summary>
    /// <param name="path">The media path.</param>
    /// <param name="expectedKey">The expected R2 key.</param>
    [Theory]
    [InlineData("/media/c++/a+b.png", "media/c++/a+b.png")]
    [InlineData("/media/my%20photo.png", "media/my photo.png")]
    [InlineData("/media/a%2Bb.png", "media/a+b.png")]
    public void ResolveBucketPath_DecodesPercentEncodingOnly(string path, string expectedKey)
    {
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystem fileSystem = R2TestInfrastructure.CreateFileSystem(s3Client);

        Assert.Equal(expectedKey, fileSystem.ResolveBucketPath(path));
    }

    /// <summary>
    /// Verifies that a missing bucket name is reported against the options parameter.
    /// </summary>
    [Fact]
    public void Constructor_MissingBucketName_ThrowsForOptions()
    {
        using var s3Client = new TestAmazonS3Client();
        CloudflareR2FileSystemOptions options = R2TestInfrastructure.CreateOptions();
        options.BucketName = null!;

        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(
            () => R2TestInfrastructure.CreateFileSystem(s3Client, options));

        Assert.Equal("options", exception.ParamName);
    }

    private static byte[] CreatePngHeader()
    {
        byte[] header = new byte[64];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(header, 0);
        return header;
    }

    /// <summary>
    /// Read-only stream that cannot seek, like an HTTP request or response body.
    /// </summary>
    private sealed class NonSeekableStream(byte[] content) : Stream
    {
        private readonly MemoryStream _inner = new(content);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
