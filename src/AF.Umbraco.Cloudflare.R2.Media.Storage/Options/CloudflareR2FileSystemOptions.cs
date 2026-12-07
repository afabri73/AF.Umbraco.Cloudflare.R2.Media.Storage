using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Options
{

    /// <summary>
    /// Defines configuration settings for a Cloudflare R2-backed Umbraco filesystem.
    /// </summary>
    /// <remarks>
    /// The options are validated at startup: the data annotations of this class and of <see cref="CacheRetention"/> are
    /// checked, and an invalid value stops the application with an <see cref="Microsoft.Extensions.Options.OptionsValidationException"/>.
    /// </remarks>
    public class CloudflareR2FileSystemOptions : IValidatableObject
    {
        /// <summary>
        /// Name of the media filesystem, used as the named-options key and as the last segment of the
        /// <c>Umbraco:Storage:CloudflareR2:Media</c> configuration section.
        /// </summary>
        public const string MediaFileSystemName = "Media";

        /// <summary>
        /// Default R2 object key prefix for original media files.
        /// </summary>
        public const string DefaultMediaBucketPrefix = "media";

        /// <summary>
        /// Default R2 object key prefix for mirrored media cache and ImageSharp transformed cache files.
        /// </summary>
        public const string DefaultCacheBucketPrefix = "cache";

        /// <summary>
        /// Default <c>Cache-Control</c> max-age, in seconds, sent with media delivered by the package middleware (7 days).
        /// </summary>
        public const int DefaultCacheControlMaxAgeSeconds = 604800;

        /// <summary>
        /// Default size, in megabytes, from which media uploads use the R2 multipart upload API.
        /// </summary>
        public const int DefaultMultipartUploadThresholdMegabytes = 64;

        /// <summary>
        /// Default size, in megabytes, up to which media opened through the filesystem is buffered in memory.
        /// </summary>
        public const int DefaultMemoryBufferThresholdMegabytes = 16;

        private string _mediaBucketPrefix = DefaultMediaBucketPrefix;
        private string _cacheBucketPrefix = DefaultCacheBucketPrefix;

        /// <summary>
        /// Gets or sets the R2 object key prefix for original media files.
        /// The value is normalized by <see cref="NormalizeBucketPrefix"/>; empty values fall back to <see cref="DefaultMediaBucketPrefix"/>.
        /// The prefix does not change the public media URL path.
        /// </summary>
        public string MediaBucketPrefix
        {
            get => _mediaBucketPrefix;
            set => _mediaBucketPrefix = NormalizeBucketPrefix(value, DefaultMediaBucketPrefix);
        }

        /// <summary>
        /// Gets or sets the R2 object key prefix for mirrored media cache and ImageSharp transformed cache files.
        /// The value is normalized by <see cref="NormalizeBucketPrefix"/>; empty values fall back to <see cref="DefaultCacheBucketPrefix"/>.
        /// </summary>
        public string CacheBucketPrefix
        {
            get => _cacheBucketPrefix;
            set => _cacheBucketPrefix = NormalizeBucketPrefix(value, DefaultCacheBucketPrefix);
        }

        /// <summary>
        /// Gets or sets the R2 bucket name.
        /// </summary>
        [Required]
        public string BucketName { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the virtual path the filesystem is mapped to. For the media filesystem it is set
        /// automatically from <c>Umbraco:CMS:Global:UmbracoMediaPath</c> and is not read from the package section.
        /// </summary>
        [Required]
        public string VirtualPath { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the cleanup settings of the R2 thumbnail cache. Its values are validated together with this object.
        /// </summary>
        [Required]
        public CloudflareR2CacheRetentionOptions CacheRetention { get; set; } = new();

        /// <summary>
        /// Gets or sets a value indicating whether the application checks at startup that the bucket is reachable with the
        /// configured credentials, and does not start when it is not. Defaults to <c>true</c>. Set it to <c>false</c> only
        /// when R2 may be unreachable while the application starts, for example in an isolated build or test environment:
        /// storage errors then surface on the first media request instead of at startup.
        /// </summary>
        public bool StartupConnectivityCheckEnabled { get; set; } = true;

        /// <summary>
        /// Gets or sets a value indicating whether every uploaded image is also copied under <see cref="CacheBucketPrefix"/>.
        /// Defaults to <c>false</c>: the package never reads the copy, so it is useful only to external consumers of the bucket.
        /// Existing copies are still removed when the source media is deleted, whatever the value.
        /// </summary>
        public bool MirroredCacheEnabled { get; set; }

        /// <summary>
        /// Gets or sets the <c>Cache-Control</c> max-age, in seconds, sent with original media served by the package middleware.
        /// Defaults to <see cref="DefaultCacheControlMaxAgeSeconds"/>; allowed range 0-31536000.
        /// </summary>
        [Range(0, 31536000)]
        public int CacheControlMaxAgeSeconds { get; set; } = DefaultCacheControlMaxAgeSeconds;

        /// <summary>
        /// Gets or sets the upload size, in megabytes, from which media is sent to R2 with a multipart upload instead of a
        /// single request. Defaults to <see cref="DefaultMultipartUploadThresholdMegabytes"/>; allowed range 5-5120.
        /// </summary>
        [Range(5, 5120)]
        public int MultipartUploadThresholdMegabytes { get; set; } = DefaultMultipartUploadThresholdMegabytes;

        /// <summary>
        /// Gets or sets the object size, in megabytes, up to which media opened through the filesystem and non-seekable upload
        /// streams are buffered in memory. Larger content is buffered in a temporary file that is deleted when the stream is closed.
        /// Defaults to <see cref="DefaultMemoryBufferThresholdMegabytes"/>; allowed range 0-1024, where 0 always uses a temporary file.
        /// </summary>
        [Range(0, 1024)]
        public int MemoryBufferThresholdMegabytes { get; set; } = DefaultMemoryBufferThresholdMegabytes;

        /// <summary>
        /// Validates the nested <see cref="CacheRetention"/> settings, which the data-annotations validation of this
        /// object does not inspect by itself.
        /// </summary>
        /// <param name="validationContext">The validation context of this object.</param>
        /// <returns>The validation errors of the nested settings, with member names prefixed by <c>CacheRetention.</c>.</returns>
        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (CacheRetention is null)
            {
                yield break;
            }

            var results = new List<ValidationResult>();
            Validator.TryValidateObject(CacheRetention, new ValidationContext(CacheRetention), results, validateAllProperties: true);

            foreach (ValidationResult result in results)
            {
                yield return new ValidationResult(
                    result.ErrorMessage,
                    [.. result.MemberNames.Select(member => $"{nameof(CacheRetention)}.{member}")]);
            }
        }

        /// <summary>
        /// Builds the global R2 S3-compatible endpoint URL for the specified Cloudflare account.
        /// </summary>
        /// <param name="accountId">The Cloudflare account identifier.</param>
        /// <returns>The account-level R2 endpoint URL.</returns>
        /// <exception cref="ArgumentException">Thrown when <paramref name="accountId"/> is null or whitespace.</exception>
        public static string BuildServiceUrl(string? accountId) => BuildServiceUrl(accountId, null);

        /// <summary>
        /// Builds the R2 S3-compatible endpoint URL for the specified Cloudflare account and bucket jurisdiction.
        /// </summary>
        /// <param name="accountId">The Cloudflare account identifier.</param>
        /// <param name="jurisdiction">The bucket jurisdiction: null, empty or <c>default</c> for the global endpoint,
        /// <c>eu</c> or <c>fedramp</c> for the jurisdiction-specific endpoint. Case-insensitive.</param>
        /// <returns>The account-level R2 endpoint URL.</returns>
        /// <exception cref="ArgumentException">Thrown when <paramref name="accountId"/> is null or whitespace,
        /// or when <paramref name="jurisdiction"/> is not a supported value.</exception>
        public static string BuildServiceUrl(string? accountId, string? jurisdiction)
        {
            if (string.IsNullOrWhiteSpace(accountId))
            {
                throw new ArgumentException("The Cloudflare account identifier is required.", nameof(accountId));
            }

            string normalizedJurisdiction = jurisdiction?.Trim().ToLowerInvariant() ?? string.Empty;

            return normalizedJurisdiction switch
            {
                "" or "default" => $"https://{accountId.Trim()}.r2.cloudflarestorage.com",
                "eu" or "fedramp" => $"https://{accountId.Trim()}.{normalizedJurisdiction}.r2.cloudflarestorage.com",
                _ => throw new ArgumentException("The R2 jurisdiction must be empty, 'default', 'eu' or 'fedramp'.", nameof(jurisdiction))
            };
        }

        /// <summary>
        /// Normalizes an R2 object key prefix: trims whitespace and leading/trailing slashes, converts backslashes
        /// to forward slashes, removes empty path segments and lowercases the result.
        /// </summary>
        /// <param name="value">The configured prefix; may be null or whitespace.</param>
        /// <param name="defaultPrefix">The prefix returned when <paramref name="value"/> is empty after normalization.</param>
        /// <returns>The normalized prefix, or <paramref name="defaultPrefix"/> when no segment remains.</returns>
        public static string NormalizeBucketPrefix(string? value, string defaultPrefix)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return defaultPrefix;
            }

            string normalized = value.Trim().Replace("\\", "/", StringComparison.Ordinal);
            normalized = string.Join("/", normalized.Split('/', StringSplitOptions.RemoveEmptyEntries));

            return string.IsNullOrWhiteSpace(normalized)
                ? defaultPrefix
                : normalized.ToLowerInvariant();
        }
    }

    /// <summary>
    /// Options that control lifecycle cleanup behavior for the R2 thumbnail cache.
    /// </summary>
    public class CloudflareR2CacheRetentionOptions
    {
        /// <summary>
        /// Gets or sets a value indicating whether normal-mode cleanup is enabled. Defaults to <c>true</c>.
        /// Ignored when <see cref="TestModeEnable"/> is <c>true</c>.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Gets or sets the age, in days, after which normal-mode cleanup removes cache objects. Defaults to 90; allowed range 1-3650.
        /// </summary>
        [Range(1, 3650)]
        public int NumberOfDays { get; set; } = 90;

        /// <summary>
        /// Gets or sets the interval, in hours, between normal-mode cleanup sweeps. Defaults to 12; allowed range 1-8760.
        /// </summary>
        [Range(1, 8760)]
        public int SweepIntervalHours { get; set; } = 12;

        /// <summary>
        /// Gets or sets the delay, in seconds, between application startup and the first cleanup sweep, so that the sweep
        /// does not compete with the Umbraco boot. Defaults to 180; allowed range 0-86400. Applies to normal and test mode.
        /// </summary>
        [Range(0, 86400)]
        public int StartupDelaySeconds { get; set; } = 180;

        /// <summary>
        /// Gets or sets a value indicating whether test-mode cleanup is enabled. When <c>true</c> it overrides <see cref="Enabled"/>.
        /// Intended for local and CI validation only.
        /// </summary>
        public bool TestModeEnable { get; set; }

        /// <summary>
        /// Gets or sets the minimum interval, in seconds, between test-mode cleanup sweeps. Defaults to 30; allowed range 5-86400.
        /// </summary>
        [Range(5, 86400)]
        public int TestModeSweepSeconds { get; set; } = 30;

        /// <summary>
        /// Gets or sets the age, in minutes, after which test-mode cleanup removes cache objects. Defaults to 10; allowed range 1-525600.
        /// </summary>
        [Range(1, 525600)]
        public int TestModeMaxAgeMinutes { get; set; } = 10;
    }
}
