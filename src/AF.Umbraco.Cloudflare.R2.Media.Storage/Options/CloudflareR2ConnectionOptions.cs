using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Options
{

    /// <summary>
    /// Defines the Cloudflare R2 account and API token settings used to connect to R2.
    /// Bound from the root <c>CloudflareR2</c> configuration section, separate from the media filesystem settings.
    /// </summary>
    /// <remarks>
    /// The endpoint is resolved in this order: <see cref="Endpoint"/> when set; otherwise the endpoint built from
    /// <see cref="AccountId"/> and the optional <see cref="Jurisdiction"/>.
    /// </remarks>
    public class CloudflareR2ConnectionOptions : IValidatableObject
    {
        /// <summary>
        /// Name of the root configuration section that contains the R2 connection settings.
        /// </summary>
        public const string SectionName = "CloudflareR2";

        /// <summary>
        /// Gets or sets the Cloudflare account identifier used to build the R2 S3-compatible endpoint
        /// (<c>https://&lt;AccountId&gt;.r2.cloudflarestorage.com</c>, or the jurisdiction-specific endpoint when
        /// <see cref="Jurisdiction"/> is set). Required unless <see cref="Endpoint"/> is set.
        /// </summary>
        public string? AccountId { get; set; }

        /// <summary>
        /// Gets or sets the access key ID of the R2 API token.
        /// </summary>
        [Required]
        public string AccessKeyId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the secret access key of the R2 API token.
        /// </summary>
        [Required]
        public string SecretAccessKey { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the jurisdiction of the bucket. Empty (default) uses the global endpoint
        /// <c>https://&lt;AccountId&gt;.r2.cloudflarestorage.com</c>; <c>eu</c> and <c>fedramp</c> use
        /// <c>https://&lt;AccountId&gt;.&lt;jurisdiction&gt;.r2.cloudflarestorage.com</c>. The value is case-insensitive.
        /// Buckets created with a jurisdiction are reachable only through the matching endpoint.
        /// </summary>
        [RegularExpression("^(?i)(|default|eu|fedramp)$", ErrorMessage = "The Jurisdiction field must be empty, 'default', 'eu' or 'fedramp'.")]
        public string? Jurisdiction { get; set; }

        /// <summary>
        /// Gets or sets the full R2 S3-compatible endpoint URL, for example
        /// <c>https://&lt;AccountId&gt;.eu.r2.cloudflarestorage.com</c>. Optional: when set it takes precedence over
        /// <see cref="AccountId"/> and <see cref="Jurisdiction"/>. It must be an absolute <c>https</c> URL.
        /// </summary>
        public string? Endpoint { get; set; }

        /// <summary>
        /// Resolves the R2 endpoint URL from <see cref="Endpoint"/> or, when it is empty, from <see cref="AccountId"/>
        /// and <see cref="Jurisdiction"/>.
        /// </summary>
        /// <returns>The endpoint URL without a trailing slash.</returns>
        /// <exception cref="ArgumentException">Thrown when neither a valid endpoint nor an account identifier is configured,
        /// or when the jurisdiction is not supported.</exception>
        public string ResolveServiceUrl()
        {
            if (string.IsNullOrWhiteSpace(Endpoint))
            {
                return CloudflareR2FileSystemOptions.BuildServiceUrl(AccountId, Jurisdiction);
            }

            if (!IsValidEndpoint(Endpoint))
            {
                throw new ArgumentException("The R2 endpoint must be an absolute https URL.", nameof(Endpoint));
            }

            return Endpoint.Trim().TrimEnd('/');
        }

        /// <summary>
        /// Validates the settings that depend on each other: <see cref="AccountId"/> is required when
        /// <see cref="Endpoint"/> is empty, and <see cref="Endpoint"/>, when set, must be an absolute <c>https</c> URL.
        /// </summary>
        /// <param name="validationContext">The validation context.</param>
        /// <returns>The validation errors, if any.</returns>
        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (string.IsNullOrWhiteSpace(Endpoint))
            {
                if (string.IsNullOrWhiteSpace(AccountId))
                {
                    yield return new ValidationResult(
                        "The AccountId field is required when Endpoint is not set.",
                        [nameof(AccountId)]);
                }
            }
            else if (!IsValidEndpoint(Endpoint))
            {
                yield return new ValidationResult(
                    "The Endpoint field must be an absolute https URL.",
                    [nameof(Endpoint)]);
            }
        }

        /// <summary>
        /// Checks that a configured endpoint is an absolute <c>https</c> URL.
        /// </summary>
        /// <param name="endpoint">The configured endpoint.</param>
        /// <returns><c>true</c> when the endpoint is valid; otherwise <c>false</c>.</returns>
        private static bool IsValidEndpoint(string endpoint) =>
            Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps;
    }
}
