using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Security.Claims;
using Umbraco.Cms.Core.Security;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Core
{
    /// <summary>
    /// Resolves the culture of the current request and the localized user-facing messages of the package.
    /// </summary>
    /// <remarks>
    /// Messages are stored in <c>Resources/CloudflareR2FileSystem*.resx</c>. Translations use neutral cultures
    /// (<c>it</c>, <c>de</c>, ...), so the standard <see cref="ResourceManager"/> fallback serves every specific culture
    /// of the same language (<c>it-IT</c>, <c>it-CH</c>, ...) and falls back to the neutral English resource otherwise.
    /// </remarks>
    internal static class CloudflareR2Localization
    {
        /// <summary>
        /// Key of the message shown when an uploaded image is not valid.
        /// </summary>
        internal const string InvalidImageFileMessage = "InvalidImageFileMessage";

        /// <summary>
        /// Key of the message shown when an upload to R2 fails.
        /// </summary>
        internal const string UploadToR2FailedMessage = "UploadToR2FailedMessage";

        /// <summary>
        /// Key of the message shown when a delete on R2 fails.
        /// </summary>
        internal const string DeleteFromR2FailedMessage = "DeleteFromR2FailedMessage";

        /// <summary>
        /// Key of the message shown when a cache write on R2 fails.
        /// </summary>
        internal const string CacheToR2FailedMessage = "CacheToR2FailedMessage";

        /// <summary>
        /// Key of the title of the validation problem response.
        /// </summary>
        internal const string FileValidationErrorTitle = "FileValidationErrorTitle";

        /// <summary>
        /// Key of the title of the storage problem response.
        /// </summary>
        internal const string StorageOperationFailedTitle = "StorageOperationFailedTitle";

        /// <summary>
        /// Manifest base name of the embedded message resources.
        /// </summary>
        private const string ResourceBaseName = "AF.Umbraco.Cloudflare.R2.Media.Storage.Resources.CloudflareR2FileSystem";

        /// <summary>
        /// Request headers that can carry an explicit user-interface culture, checked in this order.
        /// Header names are case-insensitive.
        /// </summary>
        private static readonly string[] CultureHeaderNames = ["X-UI-Culture", "X-UICulture", "X-Umbraco-Culture", "X-UMB-Culture"];

        /// <summary>
        /// Fragments of claim types that carry a culture, used after the standard <see cref="ClaimTypes.Locality"/> claim.
        /// </summary>
        private static readonly string[] CultureClaimTypeFragments = ["lang", "culture", "locale"];

        /// <summary>
        /// Resource manager shared by every component that shows a localized message.
        /// </summary>
        private static readonly ResourceManager Resources = new(ResourceBaseName, typeof(CloudflareR2Localization).Assembly);

        /// <summary>
        /// Gets a localized message and inserts the arguments into its placeholders.
        /// </summary>
        /// <param name="key">The resource key.</param>
        /// <param name="culture">The culture of the message; the neutral English resource is used when no translation exists.</param>
        /// <param name="args">The values that replace the <c>{0}</c>, <c>{1}</c>, ... placeholders.</param>
        /// <returns>The formatted message, or <paramref name="key"/> when no resource defines it. Never throws for a
        /// malformed template: the arguments are then appended to the unformatted text.</returns>
        internal static string GetMessage(string key, CultureInfo culture, params object?[] args)
        {
            string template = Resources.GetString(key, culture) ?? key;

            return Format(culture, template, args);
        }

        /// <summary>
        /// Formats a message template without throwing for a malformed template or missing arguments.
        /// </summary>
        /// <param name="culture">The culture used to format the arguments.</param>
        /// <param name="template">The composite format string.</param>
        /// <param name="args">The values that replace the placeholders.</param>
        /// <returns>The formatted text; when the template cannot be formatted, the template followed by the arguments.</returns>
        internal static string Format(CultureInfo culture, string template, params object?[] args)
        {
            if (args.Length == 0)
            {
                return template;
            }

            try
            {
                return string.Format(culture, template, args);
            }
            catch (FormatException)
            {
                return string.Concat(template, " ", string.Join(", ", args));
            }
        }

        /// <summary>
        /// Resolves the user-interface culture of a request.
        /// </summary>
        /// <param name="context">The current request, or <see langword="null"/> outside a request.</param>
        /// <returns>
        /// The first valid culture found in, in order: the explicit culture headers (<c>X-UI-Culture</c>, ...), the culture
        /// claims of the signed-in user, the language of the backoffice user, the culture selected by the ASP.NET Core
        /// request localization and the <c>Accept-Language</c> header, by quality. <see langword="null"/> when none is found.
        /// </returns>
        internal static CultureInfo? ResolveRequestCulture(HttpContext? context)
        {
            if (context is null)
            {
                return null;
            }

            foreach (string headerName in CultureHeaderNames)
            {
                if (TryGetCulture(context.Request.Headers[headerName].ToString(), out CultureInfo? headerCulture))
                {
                    return headerCulture;
                }
            }

            if (TryGetCultureFromClaims(context.User, out CultureInfo? claimCulture))
            {
                return claimCulture;
            }

            string? backOfficeLanguage = context.RequestServices?.GetService<IBackOfficeSecurityAccessor>()?.BackOfficeSecurity?.CurrentUser?.Language;
            if (TryGetCulture(backOfficeLanguage, out CultureInfo? backOfficeCulture))
            {
                return backOfficeCulture;
            }

            if (context.Features.Get<IRequestCultureFeature>()?.RequestCulture.UICulture is CultureInfo featureCulture
                && !string.IsNullOrEmpty(featureCulture.Name))
            {
                return featureCulture;
            }

            return GetCultureFromAcceptLanguage(context.Request);
        }

        /// <summary>
        /// Parses a culture name.
        /// </summary>
        /// <param name="value">The culture name, for example <c>it</c> or <c>it-IT</c>.</param>
        /// <param name="culture">The parsed culture, or <see langword="null"/> when <paramref name="value"/> is empty, not a
        /// culture predefined by the platform, or the invariant culture.</param>
        /// <returns><see langword="true"/> when a specific or neutral culture was parsed; otherwise <see langword="false"/>.</returns>
        internal static bool TryGetCulture(string? value, out CultureInfo? culture)
        {
            culture = null;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            try
            {
                // Only cultures known to the platform are accepted: ICU would otherwise build a culture from any
                // well-formed tag, so a header such as "not-a-culture" would replace a valid culture of lower priority.
                CultureInfo parsed = CultureInfo.GetCultureInfo(value.Trim(), predefinedOnly: true);
                if (string.IsNullOrEmpty(parsed.Name))
                {
                    return false;
                }

                culture = parsed;
                return true;
            }
            catch (CultureNotFoundException)
            {
                return false;
            }
        }

        /// <summary>
        /// Reads the culture of the signed-in user from its claims.
        /// </summary>
        /// <param name="user">The request user.</param>
        /// <param name="culture">The culture found, or <see langword="null"/>.</param>
        /// <returns><see langword="true"/> when an authenticated user has a claim with a valid culture.</returns>
        private static bool TryGetCultureFromClaims(ClaimsPrincipal? user, out CultureInfo? culture)
        {
            culture = null;
            if (user?.Identity?.IsAuthenticated != true)
            {
                return false;
            }

            // Umbraco stores the culture of the backoffice user in the standard locality claim.
            if (TryGetCulture(user.FindFirst(ClaimTypes.Locality)?.Value, out culture))
            {
                return true;
            }

            foreach (Claim claim in user.Claims)
            {
                if (CultureClaimTypeFragments.Any(fragment => claim.Type.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                    && TryGetCulture(claim.Value, out culture))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Gets the preferred valid culture of the <c>Accept-Language</c> header, honoring the quality values.
        /// </summary>
        /// <param name="request">The current request.</param>
        /// <returns>The culture with the highest quality, or <see langword="null"/> when the header has no valid culture.</returns>
        private static CultureInfo? GetCultureFromAcceptLanguage(HttpRequest request)
        {
            IList<StringWithQualityHeaderValue> languages = request.GetTypedHeaders().AcceptLanguage;

            foreach (StringWithQualityHeaderValue language in languages.OrderByDescending(l => l.Quality ?? 1d))
            {
                if (language.Quality != 0d && TryGetCulture(language.Value.Value, out CultureInfo? culture))
                {
                    return culture;
                }
            }

            return null;
        }
    }
}
