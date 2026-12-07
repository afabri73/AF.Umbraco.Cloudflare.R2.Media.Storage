using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Umbraco.Cms.Core.Hosting;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Core
{
    /// <summary>
    /// Implements Umbraco media filesystem operations backed by Cloudflare R2 storage.
    /// </summary>
    /// <remarks>
    /// Instances are created by <see cref="ICloudflareR2FileSystemProvider"/> from the named
    /// <see cref="CloudflareR2FileSystemOptions"/>; a new instance replaces the previous one when the options change.
    /// </remarks>
    public sealed class CloudflareR2FileSystem : ICloudflareR2FileSystem
    {
        /// <summary>
        /// Gets the log prefix used by this component.
        /// </summary>
        private const string LogPrefix = "[AFUCR2MS]";
        /// <summary>
        /// The R2 client used for every storage request.
        /// </summary>
        private readonly IAmazonS3 _r2Client;
        /// <summary>
        /// Public URL root of the media, without trailing slash, used to build media URLs.
        /// </summary>
        private readonly string _rootUrl;
        /// <summary>
        /// The normalized R2 key prefix of original media, from <see cref="CloudflareR2FileSystemOptions.MediaBucketPrefix"/>.
        /// </summary>
        private readonly string _mediaBucketPrefix;
        /// <summary>
        /// The normalized R2 key prefix of cache objects, from <see cref="CloudflareR2FileSystemOptions.CacheBucketPrefix"/>.
        /// </summary>
        private readonly string _cacheBucketPrefix;
        /// <summary>
        /// The R2 bucket that stores media and cache objects.
        /// </summary>
        private readonly string _bucketName;
        /// <summary>
        /// Absolute virtual path of the media, for example <c>/media</c>, stripped from incoming paths.
        /// </summary>
        private readonly string _rootPath;
        /// <summary>
        /// Indicates whether uploaded images are also copied under the cache prefix.
        /// </summary>
        private readonly bool _mirroredCacheEnabled;
        /// <summary>
        /// Upload size, in bytes, from which objects are sent with a multipart upload.
        /// </summary>
        private readonly long _multipartUploadThresholdBytes;
        /// <summary>
        /// Content size, in bytes, up to which streams are buffered in memory instead of a temporary file.
        /// </summary>
        private readonly long _memoryBufferThresholdBytes;
        /// <summary>
        /// The logger that records failed R2 operations and rejected images.
        /// </summary>
        private readonly ILogger<CloudflareR2FileSystem> _logger;
        /// <summary>
        /// Resolves the content type stored with uploaded objects.
        /// </summary>
        private readonly IMimeTypeResolver _mimeTypeResolver;
        /// <summary>
        /// Gives access to the current request, used to localize user-facing messages.
        /// </summary>
        private readonly IHttpContextAccessor _httpContextAccessor;

        /// <summary>
        /// Delimiter that separates the segments of an R2 object key.
        /// </summary>
        private const string Delimiter = "/";
        /// <summary>
        /// Delimiter characters trimmed from the start and end of keys.
        /// </summary>
        private static readonly char[] DelimiterChars = ['/'];

        /// <summary>
        /// Maximum number of keys accepted by a single S3 <c>DeleteObjects</c> request, imposed by the S3 API.
        /// </summary>
        internal const int MaxKeysPerDeleteRequest = 1000;

        /// <summary>
        /// Minimum multipart upload threshold, in megabytes, matching the minimum S3 part size.
        /// </summary>
        private const long MinimumMultipartUploadThresholdMegabytes = 5;

        /// <summary>
        /// Number of leading bytes read from a stream to detect its MIME type from the content signature.
        /// </summary>
        private const int MimeSniffHeaderLength = 512;

        /// <summary>
        /// Size, in bytes, of the chunks used to copy streams into a buffer.
        /// </summary>
        private const int CopyBufferSize = 81920;
        /// <summary>
        /// Number of bytes in one megabyte, used to convert the configured thresholds.
        /// </summary>
        private const long BytesPerMegabyte = 1024L * 1024L;

        /// <summary>
        /// Gets a value indicating whether physical-path adds are supported.
        /// </summary>
        public bool CanAddPhysical => false;

        /// <summary>
        /// Creates a new instance of <see cref="CloudflareR2FileSystem" />.
        /// </summary>
        /// <param name="options">The configured filesystem options.</param>
        /// <param name="hostingEnvironment">The hosting environment used to resolve virtual paths.</param>
        /// <param name="logger">The filesystem logger.</param>
        /// <param name="mimeTypeResolver">The MIME type resolver.</param>
        /// <param name="s3Client">The Cloudflare R2 client.</param>
        /// <param name="httpContextAccessor">Accessor used to resolve the request culture of user-facing messages.</param>
        /// <exception cref="ArgumentNullException">A parameter is null, or the bucket name in <paramref name="options"/> is null.</exception>
        public CloudflareR2FileSystem(CloudflareR2FileSystemOptions options, IHostingEnvironment hostingEnvironment,
            ILogger<CloudflareR2FileSystem> logger, IMimeTypeResolver mimeTypeResolver, IAmazonS3 s3Client, IHttpContextAccessor httpContextAccessor)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(hostingEnvironment);

            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _bucketName = options.BucketName ?? throw new ArgumentNullException(nameof(options), "The R2 bucket name is required.");

            _rootUrl = EnsureUrlSeparatorChar(hostingEnvironment.ToAbsolute(options.VirtualPath)).TrimEnd('/');

            _mediaBucketPrefix = CloudflareR2FileSystemOptions.NormalizeBucketPrefix(options.MediaBucketPrefix, CloudflareR2FileSystemOptions.DefaultMediaBucketPrefix);
            _cacheBucketPrefix = CloudflareR2FileSystemOptions.NormalizeBucketPrefix(options.CacheBucketPrefix, CloudflareR2FileSystemOptions.DefaultCacheBucketPrefix);
            _rootPath = hostingEnvironment.ToAbsolute(options.VirtualPath);
            _mirroredCacheEnabled = options.MirroredCacheEnabled;
            _multipartUploadThresholdBytes = Math.Max(options.MultipartUploadThresholdMegabytes, MinimumMultipartUploadThresholdMegabytes) * BytesPerMegabyte;
            _memoryBufferThresholdBytes = Math.Max(options.MemoryBufferThresholdMegabytes, 0) * BytesPerMegabyte;

            _mimeTypeResolver = mimeTypeResolver ?? throw new ArgumentNullException(nameof(mimeTypeResolver));
            _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
            _r2Client = s3Client ?? throw new ArgumentNullException(nameof(s3Client));
        }

        /// <summary>
        /// Replaces backslashes with forward slashes so that the path can be used as a URL.
        /// </summary>
        /// <param name="path">The path to normalize.</param>
        /// <returns>The path with forward slashes only.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        private static string EnsureUrlSeparatorChar(string path)
        {
            ArgumentNullException.ThrowIfNull(path);

            return path.Replace("\\", "/", StringComparison.Ordinal);
        }

        /// <summary>
        /// Lists the immediate subdirectories of the specified media directory.
        /// </summary>
        /// <param name="path">The media directory path; null or empty means the media root.</param>
        /// <returns>The subdirectory paths, relative to the media root.</returns>
        public IEnumerable<string> GetDirectories(string? path)
        {
            if (string.IsNullOrEmpty(path))
                path = "/";

            path = ResolveBucketPath(path, true);
            var request = new ListObjectsRequest
            {
                BucketName = _bucketName,
                Delimiter = Delimiter,
                Prefix = path
            };

            var response = ExecuteWithContinuation(request);
            return [.. response
                .SelectMany(p => p.CommonPrefixes ?? Enumerable.Empty<string>())
                .Select(p => RemovePrefix(p))];
        }

        /// <summary>
        /// Deletes the specified media directory, its objects and their cache entries.
        /// </summary>
        /// <param name="path">The media directory path.</param>
        /// <exception cref="CloudflareR2UserAlertException">The directory or cache cleanup could not be completed.</exception>
        public void DeleteDirectory(string path)
        {
            DeleteDirectory(path, false);
        }

        /// <summary>
        /// Deletes every object under the specified media directory prefix and their cache entries.
        /// </summary>
        /// <param name="path">The media directory path.</param>
        /// <param name="recursive">Ignored: R2 has no real directories, so every object under the prefix is always deleted.</param>
        /// <exception cref="CloudflareR2UserAlertException">The directory or cache cleanup could not be completed.</exception>
        public void DeleteDirectory(string path, bool recursive)
        {
            try
            {
                string directoryPrefix = ResolveBucketPath(path, true);

                string[] deletedSourcePaths = [.. GetKeysByPrefix(directoryPrefix)
                    .Select(key => key.TrimStart(DelimiterChars))
                    .Distinct(StringComparer.OrdinalIgnoreCase)];

                DeleteObjectsByPrefix(directoryPrefix);

                foreach (string sourcePath in deletedSourcePaths)
                {
                    DeleteMirroredCacheObjectBySourcePath(sourcePath);
                    DeleteImageCacheBySourcePath(sourcePath);
                }
            }
            catch (Exception ex)
            {
                throw CreateUserAlertException(CloudflareR2Localization.DeleteFromR2FailedMessage, "delete directory", path, ex);
            }
        }

        /// <summary>
        /// Determines whether an R2 directory prefix contains at least one object.
        /// </summary>
        /// <param name="path">The media directory path.</param>
        /// <returns><see langword="true" /> when the prefix contains an object; otherwise, <see langword="false" />.</returns>
        /// <exception cref="FileNotFoundException">R2 reports that the bucket or prefix does not exist.</exception>
        public bool DirectoryExists(string path)
        {
            var request = new ListObjectsRequest
            {
                BucketName = _bucketName,
                Prefix = ResolveBucketPath(path, true),
                MaxKeys = 1
            };

            var response = ExecuteR2Task(client => client.ListObjectsAsync(request));
            return response.S3Objects.Count > 0;
        }

        /// <summary>
        /// Adds or overwrites a file in R2, validating image content first.
        /// </summary>
        /// <param name="path">The destination media path.</param>
        /// <param name="stream">The file content.</param>
        /// <exception cref="InvalidOperationException">The image content is not valid.</exception>
        /// <exception cref="CloudflareR2UserAlertException">The upload to R2 failed.</exception>
        public void AddFile(string path, Stream stream)
        {
            AddFile(path, stream, true);
        }

        /// <summary>
        /// Adds a file to R2, validating image content first.
        /// </summary>
        /// <remarks>
        /// A seekable stream is validated and uploaded in place, without copying it. A non-seekable stream is first buffered
        /// in memory up to <see cref="CloudflareR2FileSystemOptions.MemoryBufferThresholdMegabytes"/> and in a temporary file
        /// beyond it. Content at least <see cref="CloudflareR2FileSystemOptions.MultipartUploadThresholdMegabytes"/> long is
        /// sent with a multipart upload.
        /// </remarks>
        /// <param name="path">The destination media path.</param>
        /// <param name="stream">The file content.</param>
        /// <param name="overrideIfExists">Whether an existing file at <paramref name="path"/> is overwritten.</param>
        /// <exception cref="InvalidOperationException">The file exists and <paramref name="overrideIfExists"/> is false,
        /// or the image content is not valid.</exception>
        /// <exception cref="CloudflareR2UserAlertException">The upload to R2 failed.</exception>
        public void AddFile(string path, Stream stream, bool overrideIfExists)
        {
            if (!overrideIfExists && FileExists(path))
            {
                throw new InvalidOperationException($"A file at path '{path}' already exists");
            }

            if (stream.CanSeek)
            {
                stream.Position = 0;
                ValidateImageIfNeeded(path, stream);
                AddFileFromStream(path, stream);
                return;
            }

            using Stream buffer = BufferToSeekableStream(stream, null, _memoryBufferThresholdBytes);
            ValidateImageIfNeeded(path, buffer);
            AddFileFromStream(path, buffer);
        }

        /// <summary>
        /// Adds a file to R2 from a physical file, validating image content first.
        /// </summary>
        /// <param name="path">The destination media path.</param>
        /// <param name="physicalPath">The local file to upload.</param>
        /// <param name="overrideIfExists">Whether an existing file at <paramref name="path"/> is overwritten.</param>
        /// <param name="copy">Ignored: the physical file is always uploaded and never moved.</param>
        /// <exception cref="InvalidOperationException">The file exists and <paramref name="overrideIfExists"/> is false,
        /// or the image content is not valid.</exception>
        /// <exception cref="CloudflareR2UserAlertException">The upload to R2 failed.</exception>
        public void AddFile(string path, string physicalPath, bool overrideIfExists = true, bool copy = false)
        {
            if (!overrideIfExists && FileExists(path))
            {
                throw new InvalidOperationException($"A file at path '{path}' already exists");
            }

            using (var fileStream = new FileStream(physicalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ValidateImageIfNeeded(path, fileStream);
            }

            try
            {
                UploadObject(ResolveBucketPath(path), _mimeTypeResolver.Resolve(path), null, physicalPath, new FileInfo(physicalPath).Length);
            }
            catch (Exception ex)
            {
                throw CreateUserAlertException(CloudflareR2Localization.UploadToR2FailedMessage, "upload from physical path", path, ex);
            }

            try
            {
                AddMirroredCacheFromPhysical(path, physicalPath);
            }
            catch (Exception ex)
            {
                throw CreateUserAlertException(CloudflareR2Localization.CacheToR2FailedMessage, "cache from physical path", path, ex);
            }
        }

        /// <summary>
        /// Checks with ImageSharp that the content of a raster image can be decoded; other formats, such as SVG, are not checked.
        /// </summary>
        /// <param name="path">The destination media path, whose extension selects the check.</param>
        /// <param name="stream">The content; a seekable stream is read from the start and restored to its position.</param>
        /// <exception cref="InvalidOperationException">The image content is not valid; the message is localized for the user.</exception>
        private void ValidateImageIfNeeded(string path, Stream stream)
        {
            var contentType = _mimeTypeResolver.Resolve(path);
            if (!ImageSharpValidationFileTypes.RequiresValidation(path, contentType))
            {
                return;
            }

            long initialPosition = 0;
            if (stream.CanSeek)
            {
                initialPosition = stream.Position;
                stream.Position = 0;
            }

            try
            {
                _ = Image.DetectFormat(stream) ?? throw new InvalidOperationException("unable to detect image format");
            }
            catch (Exception ex) when (ex is UnknownImageFormatException || ex is InvalidImageContentException || ex is InvalidOperationException)
            {
                var fileName = Path.GetFileName(path);

                _logger.LogWarning(ex,
                    "{LogPrefix} Invalid image rejected. Path={Path}; FileName={FileName}; ExceptionType={ExceptionType}",
                    LogPrefix,
                    path,
                    fileName,
                    ex.GetType().FullName);

                throw new InvalidOperationException(
                    GetLocalizedMessage(CloudflareR2Localization.InvalidImageFileMessage, fileName),
                    ex);
            }
            finally
            {
                if (stream.CanSeek)
                {
                    stream.Position = initialPosition;
                }
            }
        }

        /// <summary>
        /// Gets a user-facing message in the culture of the current request.
        /// </summary>
        /// <param name="key">The resource key.</param>
        /// <param name="args">The values of the message placeholders.</param>
        /// <returns>The localized message; the current UI culture is used outside a request.</returns>
        private string GetLocalizedMessage(string key, params object?[] args)
        {
            CultureInfo culture = CloudflareR2Localization.ResolveRequestCulture(_httpContextAccessor.HttpContext)
                ?? CultureInfo.CurrentUICulture;

            return CloudflareR2Localization.GetMessage(key, culture, args);
        }

        /// <summary>
        /// Uploads validated content to R2 and, when enabled, writes the mirrored cache copy.
        /// </summary>
        /// <param name="path">The destination media path.</param>
        /// <param name="inputStream">The content; a seekable stream is uploaded from the start.</param>
        /// <exception cref="CloudflareR2UserAlertException">The upload or the mirrored copy of an image failed.</exception>
        private void AddFileFromStream(string path, Stream inputStream)
        {
            if (inputStream.CanSeek)
            {
                inputStream.Position = 0;
            }

            try
            {
                UploadObject(ResolveBucketPath(path), _mimeTypeResolver.Resolve(path), inputStream, null, inputStream.Length - inputStream.Position);
            }
            catch (Exception ex)
            {
                throw CreateUserAlertException(CloudflareR2Localization.UploadToR2FailedMessage, "upload", path, ex);
            }

            try
            {
                AddMirroredCacheFromStream(path, inputStream);
            }
            catch (Exception ex)
            {
                if (!IsImageExtension(path))
                {
                    return;
                }

                throw CreateUserAlertException(CloudflareR2Localization.CacheToR2FailedMessage, "cache from stream", path, ex);
            }
        }

        /// <summary>
        /// Lists the files of the specified media directory.
        /// </summary>
        /// <param name="path">The media directory path.</param>
        /// <returns>The file paths, relative to the media root.</returns>
        public IEnumerable<string> GetFiles(string path)
        {
            return GetFiles(path, "*.*");
        }

        /// <summary>
        /// Lists the files of the specified media directory that match a simple filter.
        /// </summary>
        /// <param name="path">The media directory path.</param>
        /// <param name="filter">A file name filter such as <c>*.*</c>, <c>name*</c> or <c>*.jpg</c>: a trailing <c>*</c> in the
        /// name matches any suffix, and the extension is compared ignoring case unless it contains <c>*</c>.</param>
        /// <returns>The matching file paths, relative to the media root.</returns>
        public IEnumerable<string> GetFiles(string path, string? filter)
        {
            path = ResolveBucketPath(path, true);
            filter ??= "*.*";

            string filename = Path.GetFileNameWithoutExtension(filter);
            if (filename.EndsWith('*'))
                filename = filename[..^1];

            string ext = Path.GetExtension(filter);
            if (ext.Contains('*', StringComparison.Ordinal))
                ext = string.Empty;

            var request = new ListObjectsRequest
            {
                BucketName = _bucketName,
                Delimiter = Delimiter,
                Prefix = path + filename
            };

            var response = ExecuteWithContinuation(request);
            return [.. response
                .SelectMany(p => p.S3Objects ?? Enumerable.Empty<S3Object>())
                .Select(p => RemovePrefix(p.Key))
                .Where(p => !string.IsNullOrEmpty(p) && p.EndsWith(ext, StringComparison.OrdinalIgnoreCase))];
        }

        /// <summary>
        /// Opens the specified R2 object as a seekable stream.
        /// </summary>
        /// <remarks>
        /// Objects up to <see cref="CloudflareR2FileSystemOptions.MemoryBufferThresholdMegabytes"/> are buffered in memory;
        /// larger objects are buffered in a temporary file that is deleted when the returned stream is disposed.
        /// </remarks>
        /// <param name="path">The path.</param>
        /// <returns>A readable, seekable stream positioned at the beginning of the object content. The caller disposes it.</returns>
        /// <exception cref="FileNotFoundException">R2 reports that the object does not exist.</exception>
        public Stream OpenFile(string path)
        {
            var request = new GetObjectRequest
            {
                BucketName = _bucketName,
                Key = ResolveBucketPath(path)
            };

            using var response = ExecuteR2Task(client => client.GetObjectAsync(request));
            long? contentLength = response.ContentLength >= 0 ? response.ContentLength : null;

            return BufferToSeekableStream(response.ResponseStream, contentLength, _memoryBufferThresholdBytes);
        }

        /// <summary>
        /// Copies a stream into a seekable buffer: memory up to <paramref name="memoryThresholdBytes"/>, a temporary file beyond it.
        /// </summary>
        /// <param name="source">The stream to copy; it is read to the end and not disposed.</param>
        /// <param name="knownLength">The content length when known; null when the stream must be read to discover it.</param>
        /// <param name="memoryThresholdBytes">The largest content kept in memory.</param>
        /// <returns>A seekable stream positioned at the beginning. A temporary file is deleted when the stream is disposed.</returns>
        internal static Stream BufferToSeekableStream(Stream source, long? knownLength, long memoryThresholdBytes)
        {
            Stream buffer = knownLength > memoryThresholdBytes
                ? CreateTemporaryBufferFile()
                : new MemoryStream(knownLength.HasValue ? (int)knownLength.Value : 0);

            try
            {
                byte[] chunk = new byte[CopyBufferSize];
                int read;
                while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer is MemoryStream memoryBuffer && memoryBuffer.Length + read > memoryThresholdBytes)
                    {
                        // The content outgrew the memory threshold: move what was read so far to a temporary file.
                        Stream fileBuffer = CreateTemporaryBufferFile();
                        memoryBuffer.Position = 0;
                        memoryBuffer.CopyTo(fileBuffer);
                        memoryBuffer.Dispose();
                        buffer = fileBuffer;
                    }

                    buffer.Write(chunk, 0, read);
                }

                buffer.Position = 0;
                return buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Creates a temporary file stream that the operating system deletes when the stream is disposed.
        /// </summary>
        private static FileStream CreateTemporaryBufferFile() =>
            new(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, CopyBufferSize, FileOptions.DeleteOnClose);

        /// <summary>
        /// Uploads an object to R2 from a stream or a physical file, choosing a single request or a multipart upload by size.
        /// </summary>
        /// <param name="key">The R2 object key.</param>
        /// <param name="contentType">The content type stored with the object.</param>
        /// <param name="inputStream">The content stream, read from its current position and not closed; null when
        /// <paramref name="filePath"/> is used.</param>
        /// <param name="filePath">The physical file to upload; null when <paramref name="inputStream"/> is used.</param>
        /// <param name="length">The number of bytes to upload, used to choose the upload mode.</param>
        private void UploadObject(string key, string contentType, Stream? inputStream, string? filePath, long length)
        {
            if (length < _multipartUploadThresholdBytes)
            {
                var request = new PutObjectRequest
                {
                    BucketName = _bucketName,
                    Key = key,
                    ContentType = contentType,
                    InputStream = inputStream,
                    FilePath = filePath,
                    AutoCloseStream = false,
                    DisablePayloadSigning = true,
                    DisableDefaultChecksumValidation = true
                };

                ExecuteR2Task(client => client.PutObjectAsync(request));
                return;
            }

            var uploadRequest = new TransferUtilityUploadRequest
            {
                BucketName = _bucketName,
                Key = key,
                ContentType = contentType,
                AutoCloseStream = false,
                DisablePayloadSigning = true
            };

            if (inputStream != null)
            {
                uploadRequest.InputStream = inputStream;
            }
            else
            {
                uploadRequest.FilePath = filePath;
            }

            var transferConfig = new TransferUtilityConfig { MinSizeBeforePartUpload = _multipartUploadThresholdBytes };

            ExecuteR2Task(async client =>
            {
                // R2 requires every part except the last to have the same size, which TransferUtility guarantees.
                using var transferUtility = new TransferUtility(client, transferConfig);
                await transferUtility.UploadAsync(uploadRequest).ConfigureAwait(false);
                return true;
            });
        }

        /// <summary>
        /// Deletes the specified R2 object and its associated cache entries.
        /// </summary>
        /// <param name="path">The path.</param>
        /// <exception cref="CloudflareR2UserAlertException">The object or cache cleanup could not be completed.</exception>
        public void DeleteFile(string path)
        {
            try
            {
                string resolvedPath = ResolveBucketPath(path).TrimStart(DelimiterChars);
                var request = new DeleteObjectRequest
                {
                    BucketName = _bucketName,
                    Key = resolvedPath
                };
                ExecuteR2Task(client => client.DeleteObjectAsync(request));

                DeleteMirroredCacheObjectBySourcePath(resolvedPath);
                DeleteImageCacheBySourcePath(resolvedPath);
            }
            catch (Exception ex)
            {
                throw CreateUserAlertException(CloudflareR2Localization.DeleteFromR2FailedMessage, "delete file", path, ex);
            }
        }

        /// <summary>
        /// Determines whether the specified R2 object exists.
        /// </summary>
        /// <param name="path">The path.</param>
        /// <returns><see langword="true" /> when the object exists; otherwise, <see langword="false" />.</returns>
        /// <remarks>Authorization failures are propagated and are not treated as missing objects.</remarks>
        public bool FileExists(string path)
        {
            var request = new GetObjectMetadataRequest
            {
                BucketName = _bucketName,
                Key = ResolveBucketPath(path)
            };

            try
            {
                ExecuteR2Task(client => client.GetObjectMetadataAsync(request));
                return true;
            }
            catch (FileNotFoundException)
            {
                // Execute translates the R2 HTTP 404 response into FileNotFoundException.
                return false;
            }
        }

        /// <summary>
        /// Converts a full media path or URL into a path relative to the configured media root.
        /// </summary>
        /// <param name="fullPathOrUrl">The full media path, or an absolute <c>http</c>/<c>https</c> URL whose path is used.</param>
        /// <returns>The relative media path, or an empty string when the input is empty.</returns>
        public string GetRelativePath(string? fullPathOrUrl)
        {
            if (string.IsNullOrEmpty(fullPathOrUrl))
                return string.Empty;

            // Absolute URLs keep only their path: scheme, host and port never belong to the media path.
            if (Uri.TryCreate(fullPathOrUrl, UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            {
                fullPathOrUrl = uri.AbsolutePath;
            }

            // Strip the virtual media path.
            if (IsRootPath(fullPathOrUrl))
            {
                fullPathOrUrl = fullPathOrUrl[_rootPath.TrimEnd(DelimiterChars).Length..];
            }

            fullPathOrUrl = fullPathOrUrl.TrimStart(DelimiterChars);

            // Strip media bucket prefix.
            if (IsMediaBucketPrefixPath(fullPathOrUrl))
            {
                fullPathOrUrl = fullPathOrUrl[_mediaBucketPrefix.Length..];
                fullPathOrUrl = fullPathOrUrl.TrimStart(DelimiterChars);
            }

            return fullPathOrUrl;
        }

        /// <summary>
        /// Returns the specified path unchanged, because R2 objects have no physical path.
        /// </summary>
        /// <param name="path">The media path.</param>
        /// <returns>The same <paramref name="path"/>.</returns>
        public string GetFullPath(string path)
        {
            return path;
        }

        /// <summary>
        /// Gets the Umbraco-relative URL for the specified path. Media is always served through
        /// the Umbraco media path by <see cref="CloudflareR2FileSystemMiddleware"/>.
        /// </summary>
        /// <param name="path">The path.</param>
        /// <returns>The media URL under the Umbraco media path.</returns>
        public string GetUrl(string? path)
        {
            string bucketPath = ResolveBucketPath(path);

            return CombineUrl(_rootUrl, RemovePrefix(bucketPath));
        }

        /// <summary>
        /// Gets the last-modified timestamp reported by R2 for the specified object.
        /// </summary>
        /// <param name="path">The path.</param>
        /// <returns>The last-modified timestamp.</returns>
        /// <exception cref="FileNotFoundException">R2 reports that the object does not exist.</exception>
        public DateTimeOffset GetLastModified(string path)
        {
            var request = new GetObjectMetadataRequest
            {
                BucketName = _bucketName,
                Key = ResolveBucketPath(path)
            };

            var response = ExecuteR2Task(client => client.GetObjectMetadataAsync(request));
            return new DateTimeOffset(response.LastModified ?? DateTime.UtcNow);
        }

        /// <summary>
        /// Gets the best available creation timestamp for the specified object.
        /// </summary>
        /// <param name="path">The path.</param>
        /// <returns>The R2 last-modified timestamp because R2 does not expose an object creation timestamp.</returns>
        /// <exception cref="FileNotFoundException">R2 reports that the object does not exist.</exception>
        public DateTimeOffset GetCreated(string path)
        {
            // R2 does not expose object creation time, so use the last-modified timestamp.
            return GetLastModified(path);
        }

        /// <summary>
        /// Gets the content length reported by R2 for the specified object.
        /// </summary>
        /// <param name="path">The path.</param>
        /// <returns>The object size in bytes.</returns>
        /// <exception cref="FileNotFoundException">R2 reports that the object does not exist.</exception>
        public long GetSize(string path)
        {
            var request = new GetObjectMetadataRequest
            {
                BucketName = _bucketName,
                Key = ResolveBucketPath(path)
            };

            var response = ExecuteR2Task(client => client.GetObjectMetadataAsync(request));
            return response.ContentLength;
        }

        /// <summary>
        /// Executes an R2 operation and applies the filesystem exception mapping.
        /// </summary>
        /// <typeparam name="T">The request result type.</typeparam>
        /// <param name="request">The request delegate to execute.</param>
        /// <returns>The result returned by the request delegate.</returns>
        /// <exception cref="FileNotFoundException">R2 returns HTTP 404.</exception>
        /// <exception cref="UnauthorizedAccessException">R2 returns HTTP 401.</exception>
        private T Execute<T>(Func<IAmazonS3, T> request)
        {
            try
            {
                return request(_r2Client);
            }
            catch (AmazonS3Exception ex)
            {
                if (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                    throw new FileNotFoundException(ex.Message, ex);
                if (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    throw new UnauthorizedAccessException(ex.Message, ex);

                _logger.LogError(ex, "{LogPrefix} R2 request failed. ErrorCode={ErrorCode}, Message={Message}.", LogPrefix, ex.ErrorCode, ex.Message);
                throw;
            }
        }

        /// <summary>
        /// Executes an asynchronous AWS SDK operation through the synchronous filesystem boundary.
        /// </summary>
        /// <typeparam name="T">The AWS response type.</typeparam>
        /// <param name="request">The asynchronous R2 request to execute.</param>
        /// <returns>The completed AWS response.</returns>
        /// <remarks>
        /// The Umbraco filesystem contract is synchronous, so the AWS call is awaited synchronously. Waiting inside the
        /// <see cref="Execute{T}(Func{IAmazonS3, T})" /> delegate translates AWS exceptions in a single place.
        /// </remarks>
        private T ExecuteR2Task<T>(Func<IAmazonS3, Task<T>> request) =>
            Execute(client => request(client).ConfigureAwait(false).GetAwaiter().GetResult());

        /// <summary>
        /// Executes a list request and follows the continuation markers until every page has been returned.
        /// </summary>
        /// <param name="request">The initial list request; its marker is updated while paging.</param>
        /// <returns>An enumeration of paged R2 list responses.</returns>
        private IEnumerable<ListObjectsResponse> ExecuteWithContinuation(ListObjectsRequest request)
        {
            var response = ExecuteR2Task(client => client.ListObjectsAsync(request));
            yield return response;

            while (response.IsTruncated == true)
            {
                // R2 returns NextMarker only for delimited listings; otherwise the last key of the page is the marker.
                request.Marker = response.NextMarker ?? response.S3Objects?.LastOrDefault()?.Key;
                if (string.IsNullOrEmpty(request.Marker))
                {
                    yield break;
                }

                response = ExecuteR2Task(client => client.ListObjectsAsync(request));
                yield return response;
            }
        }

        /// <summary>
        /// Deletes every object under a key prefix, one listing page at a time, so memory use does not grow with the number of objects.
        /// </summary>
        /// <param name="prefix">The key prefix; nothing is deleted when it is empty.</param>
        private void DeleteObjectsByPrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return;
            }

            var listRequest = new ListObjectsRequest
            {
                BucketName = _bucketName,
                Prefix = prefix
            };

            foreach (ListObjectsResponse page in ExecuteWithContinuation(listRequest))
            {
                foreach (S3Object[] batch in (page.S3Objects ?? Enumerable.Empty<S3Object>()).Chunk(MaxKeysPerDeleteRequest))
                {
                    var deleteRequest = new DeleteObjectsRequest
                    {
                        BucketName = _bucketName,
                        Objects = [.. batch.Select(o => new KeyVersion { Key = o.Key })]
                    };

                    ExecuteR2Task(client => client.DeleteObjectsAsync(deleteRequest));
                }
            }
        }

        /// <summary>
        /// Logs a failed R2 operation and wraps it in an exception whose message is shown to the user.
        /// </summary>
        /// <param name="localizedMessageKey">The resource key of the user-facing message.</param>
        /// <param name="operation">The operation name written to the log.</param>
        /// <param name="path">The media path of the operation; only its file name is shown to the user.</param>
        /// <param name="ex">The failure.</param>
        /// <returns>The exception to throw.</returns>
        private CloudflareR2UserAlertException CreateUserAlertException(string localizedMessageKey, string operation, string path, Exception ex)
        {
            string fileName = Path.GetFileName(path);
            string userFriendlyPath = string.IsNullOrWhiteSpace(fileName) ? path : fileName;

            _logger.LogError(ex,
                "{LogPrefix} R2 operation failed. Operation={Operation}; Bucket={Bucket}; RootUrl={RootUrl}; Path={Path}; ExceptionType={ExceptionType}; InnerExceptionType={InnerExceptionType}; InnerExceptionMessage={InnerExceptionMessage}",
                LogPrefix,
                operation,
                _bucketName,
                _rootUrl,
                path,
                ex.GetType().FullName,
                ex.InnerException?.GetType().FullName ?? "none",
                ex.InnerException?.Message ?? "none");

            return new CloudflareR2UserAlertException(GetLocalizedMessage(localizedMessageKey, userFriendlyPath), ex);
        }

        /// <summary>
        /// Writes the mirrored cache copy of an uploaded image when <see cref="CloudflareR2FileSystemOptions.MirroredCacheEnabled"/> is set.
        /// </summary>
        /// <param name="path">The media path of the source.</param>
        /// <param name="inputStream">The source content; a seekable stream is copied from the start.</param>
        private void AddMirroredCacheFromStream(string path, Stream inputStream)
        {
            if (!_mirroredCacheEnabled || !ShouldCacheImage(path, inputStream))
            {
                return;
            }

            if (inputStream.CanSeek)
            {
                inputStream.Position = 0;
            }

            var cacheRequest = new PutObjectRequest
            {
                BucketName = _bucketName,
                Key = BuildMirroredCacheKey(ResolveBucketPath(path)),
                ContentType = _mimeTypeResolver.Resolve(path),
                InputStream = inputStream,
                AutoCloseStream = false,
                DisablePayloadSigning = true,
                DisableDefaultChecksumValidation = true
            };

            ExecuteR2Task(client => client.PutObjectAsync(cacheRequest));
        }

        /// <summary>
        /// Writes the mirrored cache copy of a physical file when <see cref="CloudflareR2FileSystemOptions.MirroredCacheEnabled"/> is set.
        /// </summary>
        /// <param name="path">The media path of the source.</param>
        /// <param name="physicalPath">The local file to copy.</param>
        private void AddMirroredCacheFromPhysical(string path, string physicalPath)
        {
            if (!_mirroredCacheEnabled)
            {
                return;
            }

            var cacheRequest = new PutObjectRequest
            {
                BucketName = _bucketName,
                Key = BuildMirroredCacheKey(ResolveBucketPath(path)),
                ContentType = _mimeTypeResolver.Resolve(path),
                FilePath = physicalPath,
                DisablePayloadSigning = true,
                DisableDefaultChecksumValidation = true
            };

            ExecuteR2Task(client => client.PutObjectAsync(cacheRequest));
        }

        /// <summary>
        /// Deletes the mirrored cache copy of a source object, whether or not it exists.
        /// </summary>
        /// <param name="sourcePath">The R2 key of the source object.</param>
        private void DeleteMirroredCacheObjectBySourcePath(string sourcePath)
        {
            string cacheKey = BuildMirroredCacheKey(sourcePath);
            var request = new DeleteObjectRequest
            {
                BucketName = _bucketName,
                Key = cacheKey
            };

            ExecuteR2Task(client => client.DeleteObjectAsync(request));
        }

        /// <summary>
        /// Builds the R2 cache key for a given source path by normalizing delimiters,
        /// stripping the configured bucket prefix, and prepending the cache folder.
        /// </summary>
        /// <param name="sourcePath">The full R2 source key.</param>
        /// <returns>The corresponding cache key under the configured <see cref="CloudflareR2FileSystemOptions.CacheBucketPrefix"/>.</returns>
        private string BuildMirroredCacheKey(string sourcePath)
        {
            string cacheSourcePath = GetCacheSourcePath(NormalizeSourceKey(sourcePath));
            return $"{_cacheBucketPrefix}/{cacheSourcePath}";
        }

        /// <summary>
        /// Lists the keys of every object under a key prefix.
        /// </summary>
        /// <param name="prefix">The key prefix; an empty prefix returns no keys.</param>
        /// <returns>The object keys.</returns>
        private IEnumerable<string> GetKeysByPrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return [];
            }

            var listRequest = new ListObjectsRequest
            {
                BucketName = _bucketName,
                Prefix = prefix
            };

            return [.. ExecuteWithContinuation(listRequest)
                .SelectMany(p => p.S3Objects ?? Enumerable.Empty<S3Object>())
                .Select(p => p.Key)];
        }

        /// <summary>
        /// Deletes the ImageSharp cache entries generated from a source object.
        /// </summary>
        /// <remarks>
        /// <see cref="CloudflareR2ScopedCacheHash"/> stores every entry of a source under
        /// <c>{CacheBucketPrefix}/{escaped media path}/</c>, where the media path is the source key without the media prefix,
        /// so a single prefix deletion removes all of them and never touches the cache of other sources.
        /// </remarks>
        /// <param name="sourcePath">The R2 key of the source object.</param>
        private void DeleteImageCacheBySourcePath(string sourcePath)
        {
            string cacheSourcePath = GetCacheSourcePath(NormalizeSourceKey(sourcePath));
            if (string.IsNullOrWhiteSpace(cacheSourcePath))
            {
                return;
            }

            DeleteObjectsByPrefix($"{_cacheBucketPrefix}/{CloudflareR2ScopedCacheHash.EscapeCachePath(cacheSourcePath)}/");
        }

        /// <summary>
        /// Normalizes a source key for cache lookups: trims spaces and leading delimiters, converts backslashes and lowercases it,
        /// matching the lowercase layout of the cache keys.
        /// </summary>
        /// <param name="sourcePath">The R2 key of the source object.</param>
        /// <returns>The normalized key.</returns>
        private static string NormalizeSourceKey(string sourcePath) =>
            sourcePath
                .Trim()
                .Replace("\\", Delimiter, StringComparison.Ordinal)
                .TrimStart(DelimiterChars)
                .ToLowerInvariant();

        /// <summary>
        /// Gets the path of a source object relative to the media prefix, used to build its cache keys.
        /// </summary>
        /// <param name="normalizedPath">The normalized, lowercase source key.</param>
        /// <returns>The source path without the leading media prefix, or <paramref name="normalizedPath"/> when it has none.</returns>
        private string GetCacheSourcePath(string normalizedPath) =>
            IsMediaBucketPrefixPath(normalizedPath)
                ? normalizedPath[_mediaBucketPrefix.Length..].TrimStart(DelimiterChars)
                : normalizedPath;

        /// <summary>
        /// Converts a media path, URL path or R2 key into the full R2 object key under the configured media prefix.
        /// </summary>
        /// <param name="path">The media path to resolve; null or empty resolves to the media prefix itself.</param>
        /// <param name="isDir">Whether the path denotes a directory, in which case the key ends with a delimiter.</param>
        /// <returns>The percent-decoded R2 object key, prefixed with the configured media prefix.</returns>
        public string ResolveBucketPath(string? path, bool isDir = false)
        {
            if (string.IsNullOrEmpty(path))
                return _mediaBucketPrefix;

            // Normalize backslashes to the key delimiter.
            path = path.Replace("\\", Delimiter, StringComparison.Ordinal);

            // Strip root path without matching partial sibling paths.
            if (IsRootPath(path))
            {
                path = path[_rootPath.TrimEnd(DelimiterChars).Length..];
                path = path.TrimStart(DelimiterChars);
            }

            if (path.StartsWith(Delimiter, StringComparison.Ordinal))
                path = path[1..];

            // Remove key prefix if duplicate, without matching partial sibling prefixes.
            if (IsMediaBucketPrefixPath(path))
                path = path[_mediaBucketPrefix.Length..];

            if (isDir && !path.EndsWith(Delimiter, StringComparison.Ordinal))
                path = string.Concat(path, Delimiter);

            if (path.StartsWith(Delimiter, StringComparison.Ordinal))
                path = path[1..];

            // Percent-decoding only: unlike form decoding, a "+" in a file name stays a "+" and is not turned into a space.
            return string.Concat(_mediaBucketPrefix, "/", Uri.UnescapeDataString(path));
        }

        /// <summary>
        /// Removes the configured R2 bucket prefix from an object key and normalizes delimiters.
        /// </summary>
        /// <param name="key">The full R2 key.</param>
        /// <returns>The normalized key without bucket prefix.</returns>
        private string RemovePrefix(string key)
        {
            if (IsMediaBucketPrefixPath(key))
                key = key[_mediaBucketPrefix.Length..];

            return key.Trim(DelimiterChars);
        }

        /// <summary>
        /// Determines whether a path equals the configured media prefix or starts with it followed by a delimiter.
        /// </summary>
        /// <param name="path">The path or key to test.</param>
        /// <returns><see langword="true" /> when the path is under the media prefix, ignoring case; otherwise, <see langword="false" />.</returns>
        private bool IsMediaBucketPrefixPath(string path) =>
            !string.IsNullOrEmpty(_mediaBucketPrefix)
            && (path.Equals(_mediaBucketPrefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(_mediaBucketPrefix + Delimiter, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Determines whether a path equals the media virtual root path or starts with it followed by a delimiter.
        /// </summary>
        /// <param name="path">The path to test.</param>
        /// <returns><see langword="true" /> when the path is under the media root path, ignoring case; otherwise, <see langword="false" />.</returns>
        private bool IsRootPath(string path) =>
            !string.IsNullOrEmpty(_rootPath)
            && (path.Equals(_rootPath, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(_rootPath.TrimEnd(DelimiterChars) + Delimiter, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Joins a root URL and a relative path with exactly one slash between them.
        /// </summary>
        /// <param name="root">The root URL.</param>
        /// <param name="path">The relative path; when null or whitespace, <paramref name="root"/> is returned unchanged.</param>
        /// <returns>The combined URL.</returns>
        private static string CombineUrl(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return root;
            }

            return string.Concat(root.TrimEnd('/'), "/", path.TrimStart('/'));
        }

        /// <summary>
        /// Determines whether an upload is an image that the mirrored cache copies, from its content signature or, when
        /// the signature is unknown, from its extension.
        /// </summary>
        /// <param name="path">The media path of the upload.</param>
        /// <param name="inputStream">The upload content.</param>
        /// <returns><see langword="true"/> for an image.</returns>
        private static bool ShouldCacheImage(string path, Stream inputStream)
        {
            var mimeType = TryDetectMimeType(inputStream);
            if (!string.IsNullOrWhiteSpace(mimeType))
            {
                return mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            }

            return IsImageExtension(path);
        }

        /// <summary>
        /// Detects the MIME type of common image formats from the first bytes of a seekable stream.
        /// </summary>
        /// <param name="inputStream">The content; its position is restored.</param>
        /// <returns>The detected image MIME type, or <see langword="null"/> when the stream is not seekable or the signature is unknown.</returns>
        private static string? TryDetectMimeType(Stream inputStream)
        {
            if (!inputStream.CanSeek)
            {
                return null;
            }

            var originalPosition = inputStream.Position;
            try
            {
                var header = new byte[MimeSniffHeaderLength];
                var bytesRead = inputStream.Read(header, 0, header.Length);

                if (bytesRead >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
                {
                    return "image/jpeg";
                }

                if (bytesRead >= 8
                    && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
                    && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
                {
                    return "image/png";
                }

                if (bytesRead >= 6 && header[0] == 0x47 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x38)
                {
                    return "image/gif";
                }

                if (bytesRead >= 12
                    && header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46
                    && header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50)
                {
                    return "image/webp";
                }

                if (bytesRead >= 4 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0x00)
                {
                    return "image/x-icon";
                }

                if (bytesRead >= 12
                    && header[4] == 0x66 && header[5] == 0x74 && header[6] == 0x79 && header[7] == 0x70
                    && ((header[8] == 0x61 && header[9] == 0x76 && header[10] == 0x69 && header[11] == 0x66)
                        || (header[8] == 0x61 && header[9] == 0x76 && header[10] == 0x69 && header[11] == 0x73)))
                {
                    return "image/avif";
                }

                if (bytesRead > 0)
                {
                    var sample = System.Text.Encoding.UTF8.GetString(header, 0, bytesRead);
                    if (sample.Contains("<svg", StringComparison.OrdinalIgnoreCase))
                    {
                        return "image/svg+xml";
                    }
                }

                return null;
            }
            finally
            {
                inputStream.Position = originalPosition;
            }
        }

        /// <summary>
        /// Determines whether a path has the extension of an image format handled by the mirrored cache.
        /// </summary>
        /// <param name="path">The media path.</param>
        /// <returns><see langword="true"/> for a known image extension, ignoring case.</returns>
        private static bool IsImageExtension(string path)
        {
            var extension = Path.GetExtension(path);
            if (string.IsNullOrWhiteSpace(extension))
            {
                return false;
            }

            return extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".svg", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".ico", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".avif", StringComparison.OrdinalIgnoreCase);
        }
    }
}
