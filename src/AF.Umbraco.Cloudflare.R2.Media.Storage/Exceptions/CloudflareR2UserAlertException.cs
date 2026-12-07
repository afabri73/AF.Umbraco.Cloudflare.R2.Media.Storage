using System;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Exceptions
{

    /// <summary>
    /// Represents a storage exception intended to be shown to users with a localized message.
    /// </summary>
    public class CloudflareR2UserAlertException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CloudflareR2UserAlertException"/> class.
        /// </summary>
        /// <param name="message">Localized user-facing message.</param>
        public CloudflareR2UserAlertException(string message)
            : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="CloudflareR2UserAlertException"/> class.
        /// </summary>
        /// <param name="message">Localized user-facing message.</param>
        /// <param name="innerException">Inner exception.</param>
        public CloudflareR2UserAlertException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
