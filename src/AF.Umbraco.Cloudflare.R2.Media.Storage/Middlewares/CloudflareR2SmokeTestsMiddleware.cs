using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Umbraco.Cms.Core;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Middlewares
{
    /// <summary>
    /// Serves the opt-in smoke endpoints used by local and CI host validation.
    /// The middleware is registered only when the <c>AF_SMOKE_TESTS</c> environment variable is <c>1</c>, and it is added to
    /// the request pipeline only in the <c>Development</c> hosting environment, because the health endpoint is unauthenticated.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><c>GET /smoke/health</c> returns <c>{"status":"ok"}</c> once the host has started.</description></item>
    /// <item><description><c>POST /smoke/media-upload</c> requires an authenticated user: an anonymous request receives HTTP 401
    /// and nothing is written to R2. An authenticated request writes a temporary object through the media filesystem, reads it back,
    /// deletes it and returns <c>{"status":"ok","content":"smoke-upload"}</c>. Any failure returns HTTP 500.</description></item>
    /// </list>
    /// <para>
    /// The middleware runs before the Umbraco authentication middleware, and the backoffice sign-in cookie belongs to a dedicated
    /// scheme that is not the default one. A request is therefore authenticated when <see cref="HttpContext.User"/> already carries
    /// an authenticated identity or when the backoffice scheme (<see cref="Constants.Security.BackOfficeAuthenticationType"/>)
    /// authenticates it, as it does for the cookie issued by the backoffice login endpoint.
    /// </para>
    /// </remarks>
    /// <param name="fileSystemProvider">The provider of the named R2 filesystems.</param>
    /// <param name="logger">The logger used to report smoke test failures.</param>
    public class CloudflareR2SmokeTestsMiddleware(ICloudflareR2FileSystemProvider fileSystemProvider, ILogger<CloudflareR2SmokeTestsMiddleware> logger) : IMiddleware
    {
        /// <summary>
        /// Prefix that identifies the package log entries.
        /// </summary>
        private const string LogPrefix = "[AFUCR2MS]";

        /// <summary>
        /// Content written to and read back from R2 by the media upload smoke test.
        /// </summary>
        private const string SmokePayload = "smoke-upload";

        /// <summary>
        /// Handles the smoke endpoints and passes every other request to the next middleware.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="next">The next middleware in the pipeline.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        public async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/smoke/health")
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"status\":\"ok\"}", context.RequestAborted).ConfigureAwait(false);
                return;
            }

            if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path == "/smoke/media-upload")
            {
                if (!await IsAuthenticatedAsync(context).ConfigureAwait(false))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await RunMediaUploadSmokeTestAsync(context).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        }

        /// <summary>
        /// Determines whether the request comes from an authenticated user. When <see cref="HttpContext.User"/> is anonymous,
        /// the request is authenticated with the Umbraco backoffice scheme and, on success, the resulting principal is assigned
        /// to <see cref="HttpContext.User"/>.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <returns><see langword="true"/> when the request carries an authenticated identity; otherwise <see langword="false"/>.</returns>
        private static async Task<bool> IsAuthenticatedAsync(HttpContext context)
        {
            if (context.User.Identity?.IsAuthenticated == true)
            {
                return true;
            }

            AuthenticateResult result = await context.AuthenticateAsync(Constants.Security.BackOfficeAuthenticationType).ConfigureAwait(false);
            if (result.Succeeded && result.Principal.Identity?.IsAuthenticated == true)
            {
                context.User = result.Principal;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Uploads, reads back and deletes a temporary media object, so that the smoke test leaves no objects in the bucket.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        private async Task RunMediaUploadSmokeTestAsync(HttpContext context)
        {
            string path = $"/smoke/{Guid.NewGuid():N}.txt";
            bool uploaded = false;

            try
            {
                ICloudflareR2FileSystem fileSystem = fileSystemProvider.GetFileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName);

                using (var payload = new MemoryStream(Encoding.UTF8.GetBytes(SmokePayload)))
                {
                    fileSystem.AddFile(path, payload, true);
                    uploaded = true;
                }

                if (!fileSystem.FileExists(path))
                {
                    await WriteFailureAsync(context, "Uploaded file was not found in media storage.").ConfigureAwait(false);
                    return;
                }

                string content;
                using (Stream stream = fileSystem.OpenFile(path))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    content = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
                }

                fileSystem.DeleteFile(path);
                uploaded = false;

                if (fileSystem.FileExists(path))
                {
                    await WriteFailureAsync(context, "Uploaded file was not deleted from media storage.").ConfigureAwait(false);
                    return;
                }

                if (!string.Equals(content, SmokePayload, StringComparison.Ordinal))
                {
                    await WriteFailureAsync(context, "Uploaded file content does not match the smoke payload.").ConfigureAwait(false);
                    return;
                }

                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync($"{{\"status\":\"ok\",\"content\":\"{SmokePayload}\"}}", context.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{LogPrefix} Smoke test media upload failed.", LogPrefix);
                await WriteFailureAsync(context, "Smoke test media upload failed.").ConfigureAwait(false);
            }
            finally
            {
                if (uploaded)
                {
                    TryDeleteSmokeObject(path);
                }
            }
        }

        /// <summary>
        /// Removes a smoke object left behind by a failed run. Failures are logged and not rethrown,
        /// so that the original smoke test result is preserved.
        /// </summary>
        /// <param name="path">The media path of the smoke object.</param>
        private void TryDeleteSmokeObject(string path)
        {
            try
            {
                fileSystemProvider.GetFileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName).DeleteFile(path);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{LogPrefix} Smoke test object {Path} could not be deleted.", LogPrefix, path);
            }
        }

        /// <summary>
        /// Writes an HTTP 500 response with a plain-text failure message.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="message">The failure message.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        private static Task WriteFailureAsync(HttpContext context, string message)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return context.Response.WriteAsync(message, context.RequestAborted);
        }
    }
}
