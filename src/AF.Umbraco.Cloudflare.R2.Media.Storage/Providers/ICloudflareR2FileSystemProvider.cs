namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Providers
{
    /// <summary>
    /// Provides access to named Cloudflare R2 filesystem instances.
    /// </summary>
    public interface ICloudflareR2FileSystemProvider
    {
        /// <summary>
        /// Get the file system by its <paramref name="name" />.
        /// </summary>
        /// <param name="name">The name of the <see cref="ICloudflareR2FileSystem" />.</param>
        /// <returns>
        /// The <see cref="ICloudflareR2FileSystem" />.
        /// </returns>
        ICloudflareR2FileSystem GetFileSystem(string name);
    }
}
