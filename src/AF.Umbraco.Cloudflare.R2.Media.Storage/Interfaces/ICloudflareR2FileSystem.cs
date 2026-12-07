using Umbraco.Cms.Core.IO;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Interfaces
{
    /// <summary>
    /// Extends Umbraco's filesystem abstraction with Cloudflare R2-specific operations.
    /// </summary>
    public interface ICloudflareR2FileSystem : IFileSystem
    {
        /// <summary>
        /// Resolves an Umbraco media path into an R2 object key or key prefix.
        /// </summary>
        /// <param name="path">The media path, URL path or R2 key; null or empty resolves to the media prefix.</param>
        /// <param name="isDir">Whether the path should be normalized as a directory prefix.</param>
        /// <returns>The resolved R2 key.</returns>
        string ResolveBucketPath(string? path, bool isDir = false);
    }
}
