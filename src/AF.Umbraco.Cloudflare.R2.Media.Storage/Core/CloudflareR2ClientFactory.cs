using Amazon.Runtime;
using Amazon.S3;
using System;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Core
{

    /// <summary>
    /// Creates AWS SDK S3 clients configured for the Cloudflare R2 S3-compatible endpoint.
    /// </summary>
    public static class CloudflareR2ClientFactory
    {
        /// <summary>
        /// Dependency-injection key of the package-owned R2 client. A keyed registration keeps the
        /// package client isolated from any <see cref="IAmazonS3"/> registered by the host application.
        /// </summary>
        public const string ServiceKey = "AF.Umbraco.Cloudflare.R2.Media.Storage";

        /// <summary>
        /// Signing region required by Cloudflare R2.
        /// </summary>
        public const string AuthenticationRegion = "auto";

        /// <summary>
        /// Creates an S3 client bound to the R2 endpoint of the configured Cloudflare account.
        /// </summary>
        /// <param name="options">The R2 connection options providing account and credential values.</param>
        /// <returns>A configured <see cref="AmazonS3Client"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException">Thrown when the endpoint cannot be resolved (missing account identifier,
        /// unsupported jurisdiction or invalid endpoint URL) or when the credentials are missing.</exception>
        public static AmazonS3Client CreateClient(CloudflareR2ConnectionOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.AccessKeyId))
            {
                throw new ArgumentException("The R2 access key ID is required.", nameof(options));
            }

            if (string.IsNullOrWhiteSpace(options.SecretAccessKey))
            {
                throw new ArgumentException("The R2 secret access key is required.", nameof(options));
            }

            var credentials = new BasicAWSCredentials(options.AccessKeyId.Trim(), options.SecretAccessKey.Trim());

            return new AmazonS3Client(credentials, CreateConfigForServiceUrl(options.ResolveServiceUrl()));
        }

        /// <summary>
        /// Creates the S3 client configuration for the global R2 endpoint of the specified account.
        /// </summary>
        /// <param name="accountId">The Cloudflare account identifier.</param>
        /// <returns>The client configuration.</returns>
        public static AmazonS3Config CreateConfig(string? accountId) => CreateConfig(accountId, null);

        /// <summary>
        /// Creates the S3 client configuration for the R2 endpoint of the specified account and bucket jurisdiction.
        /// </summary>
        /// <param name="accountId">The Cloudflare account identifier.</param>
        /// <param name="jurisdiction">The bucket jurisdiction (null, empty, <c>default</c>, <c>eu</c> or <c>fedramp</c>).</param>
        /// <returns>The client configuration.</returns>
        /// <exception cref="ArgumentException">Thrown when the account identifier is missing or the jurisdiction is not supported.</exception>
        public static AmazonS3Config CreateConfig(string? accountId, string? jurisdiction) =>
            CreateConfigForServiceUrl(CloudflareR2FileSystemOptions.BuildServiceUrl(accountId, jurisdiction));

        /// <summary>
        /// Creates the S3 client configuration with the R2 compatibility settings for the specified endpoint URL.
        /// </summary>
        /// <param name="serviceUrl">The resolved R2 endpoint URL.</param>
        /// <returns>The client configuration.</returns>
        private static AmazonS3Config CreateConfigForServiceUrl(string serviceUrl) => new()
        {
            ServiceURL = serviceUrl,
            AuthenticationRegion = AuthenticationRegion,
            ForcePathStyle = true,
            // R2 does not accept every flexible checksum emitted by default by recent AWS SDK versions:
            // checksums are sent and validated only when an operation requires them.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        };
    }
}
