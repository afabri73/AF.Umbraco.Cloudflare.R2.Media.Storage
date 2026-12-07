using Microsoft.Extensions.Options;
using SixLabors.ImageSharp.Web.Caching;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Umbraco.Cms.Core.Hosting;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Core
{
    /// <summary>
    /// Creates ImageSharp cache keys grouped by source media, so that every transformed image of a media item is stored
    /// under one folder that is removed when the media item is deleted.
    /// </summary>
    /// <remarks>
    /// The key has the form <c>{media path}/{hash}{extension}</c>. The media path is the request path without the Umbraco
    /// media path (<c>Umbraco:CMS:Global:UmbracoMediaPath</c>, normally <c>/media</c>), lowercased and percent-encoded once,
    /// which equals the source object key without <see cref="CloudflareR2FileSystemOptions.MediaBucketPrefix"/>.
    /// <see cref="CloudflareR2FileSystemImageCache"/> places the key under <see cref="CloudflareR2FileSystemOptions.CacheBucketPrefix"/>.
    /// </remarks>
    /// <param name="options">The named filesystem options; the media options provide the media virtual path.</param>
    /// <param name="hostingEnvironment">The hosting environment used to resolve the media virtual path.</param>
    public sealed class CloudflareR2ScopedCacheHash(
        IOptionsMonitor<CloudflareR2FileSystemOptions> options,
        IHostingEnvironment hostingEnvironment) : ICacheHash
    {
        /// <summary>
        /// Minimum number of hexadecimal characters kept from the hash, whatever length is requested.
        /// </summary>
        private const uint MinimumHashLength = 8;

        /// <summary>
        /// Extension used when the source path has none.
        /// </summary>
        private const string DefaultExtension = ".img";

        /// <summary>
        /// Folder used for values without a usable path.
        /// </summary>
        private const string UnknownFolder = "unknown";

        /// <summary>
        /// The named filesystem options, read at every call so configuration changes apply immediately.
        /// </summary>
        private readonly IOptionsMonitor<CloudflareR2FileSystemOptions> _options = options ?? throw new ArgumentNullException(nameof(options));

        /// <summary>
        /// The hosting environment used to resolve the media virtual path.
        /// </summary>
        private readonly IHostingEnvironment _hostingEnvironment = hostingEnvironment ?? throw new ArgumentNullException(nameof(hostingEnvironment));

        /// <summary>
        /// Creates the cache key of an ImageSharp request.
        /// </summary>
        /// <param name="value">The ImageSharp cache key input: the request path, relative or absolute, followed by the commands.</param>
        /// <param name="length">The requested hash length, raised to at least eight characters.</param>
        /// <returns>The cache key, relative to the cache prefix.</returns>
        public string Create(string value, uint length)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return $"{UnknownFolder}/empty{DefaultExtension}";
            }

            string pathPart = GetSourcePath(value);
            string extension = Path.GetExtension(pathPart);
            if (string.IsNullOrWhiteSpace(extension))
            {
                extension = DefaultExtension;
            }

            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
            int safeLength = (int)Math.Max(MinimumHashLength, Math.Min(length, (uint)hash.Length));

            return $"{EscapeCachePath(pathPart)}/{hash[..safeLength]}{extension}";
        }

        /// <summary>
        /// Percent-encodes a media path for use in a cache key, keeping the <c>/</c> separators.
        /// </summary>
        /// <param name="path">The unescaped media path.</param>
        /// <returns>The encoded path.</returns>
        internal static string EscapeCachePath(string path) =>
            Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.Ordinal);

        /// <summary>
        /// Extracts the source media path from the cache key input: removes the query, the scheme and host of an absolute
        /// URL and the media virtual path, decodes it and lowercases it.
        /// </summary>
        /// <param name="value">The cache key input.</param>
        /// <returns>The source media path, or <c>unknown</c> when nothing remains.</returns>
        private string GetSourcePath(string value)
        {
            string pathPart = value;
            int queryIndex = pathPart.IndexOf('?', StringComparison.Ordinal);
            if (queryIndex >= 0)
            {
                pathPart = pathPart[..queryIndex];
            }

            if (Uri.TryCreate(pathPart, UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            {
                pathPart = uri.AbsolutePath;
            }

            pathPart = Uri.UnescapeDataString(pathPart.Trim())
                .Replace("\\", "/", StringComparison.Ordinal)
                .TrimStart('/')
                .ToLowerInvariant();

            string mediaRoot = GetMediaRoot();
            if (mediaRoot.Length > 0)
            {
                if (pathPart.Equals(mediaRoot, StringComparison.Ordinal))
                {
                    pathPart = string.Empty;
                }
                else if (pathPart.StartsWith(mediaRoot + "/", StringComparison.Ordinal))
                {
                    pathPart = pathPart[(mediaRoot.Length + 1)..];
                }
            }

            return string.IsNullOrWhiteSpace(pathPart) ? UnknownFolder : pathPart;
        }

        /// <summary>
        /// Gets the media virtual path without leading and trailing slashes, lowercased, for example <c>media</c>.
        /// </summary>
        /// <returns>The media root, or an empty string when no virtual path is configured.</returns>
        private string GetMediaRoot()
        {
            string virtualPath = _options.Get(CloudflareR2FileSystemOptions.MediaFileSystemName).VirtualPath;
            if (string.IsNullOrWhiteSpace(virtualPath))
            {
                return string.Empty;
            }

            return _hostingEnvironment.ToAbsolute(virtualPath).Trim('/').ToLowerInvariant();
        }
    }
}
