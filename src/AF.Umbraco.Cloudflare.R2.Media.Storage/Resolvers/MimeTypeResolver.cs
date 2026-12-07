using Microsoft.AspNetCore.StaticFiles;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Resolvers
{
    /// <summary>
    /// Resolves MIME types using ASP.NET Core's file extension content type provider.
    /// </summary>
    internal class MimeTypeResolver : IMimeTypeResolver
    {
        /// <summary>
        /// Shared provider holding the default ASP.NET Core extension-to-MIME-type mappings; it is only read.
        /// </summary>
        private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();

        /// <summary>
        /// Resolves the MIME type for the specified file name from its extension.
        /// </summary>
        /// <param name="filename">The file path or file name.</param>
        /// <returns>The MIME type mapped to the extension, or <c>application/octet-stream</c> when the extension is unknown.</returns>
        public string Resolve(string filename)
        {
            ContentTypeProvider.TryGetContentType(filename, out string? contentType);
            return contentType ?? "application/octet-stream";
        }
    }
}
