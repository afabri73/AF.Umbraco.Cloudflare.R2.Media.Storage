using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Middlewares
{

    /// <summary>
    /// Intercepts media upload requests and returns localized, user-friendly error payloads.
    /// </summary>
    /// <remarks>
    /// Invalid images are rejected when the backoffice uploads them to the Management API temporary-file endpoint, before
    /// the media item is saved. The request culture is applied to the thread only for Management API requests, so that
    /// date and number formatting of the rest of the site is never altered. Logs never include the user name or the user agent.
    /// </remarks>
    /// <param name="logger">Logger instance.</param>
    public class CloudflareR2UploadValidationExceptionMiddleware(ILogger<CloudflareR2UploadValidationExceptionMiddleware> logger) : IMiddleware
    {
        /// <summary>
        /// Standard log prefix used by this package.
        /// </summary>
        private const string LogPrefix = "[AFUCR2MS]";
        /// <summary>
        /// Culture of the messages when the request has none: the language of the neutral resources.
        /// </summary>
        private static readonly CultureInfo DefaultCulture = CultureInfo.GetCultureInfo("en-US");
        /// <summary>
        /// The logger that records rejected uploads and storage failures.
        /// </summary>
        private readonly ILogger<CloudflareR2UploadValidationExceptionMiddleware> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        /// <summary>
        /// Base path of the Umbraco Management API used by the backoffice.
        /// </summary>
        internal const string ManagementApiPath = "/umbraco/management/api";
        /// <summary>
        /// Content type of RFC 9457 problem details responses.
        /// </summary>
        private const string ProblemJsonContentType = "application/problem+json";
        /// <summary>
        /// Management API endpoint that receives file binaries uploaded from the backoffice before a media item is saved.
        /// </summary>
        internal const string TemporaryFileUploadPath = "/umbraco/management/api/v1/temporary-file";

        /// <summary>
        /// Invokes the middleware pipeline.
        /// </summary>
        /// <param name="context">The HTTP context.</param>
        /// <param name="next">The next request delegate.</param>
        /// <returns>A task that completes when request processing is finished.</returns>
        public async Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            CultureInfo originalCulture = CultureInfo.CurrentCulture;
            CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                if (IsManagementApiRequest(context.Request))
                {
                    CultureInfo requestCulture = CloudflareR2Localization.ResolveRequestCulture(context) ?? DefaultCulture;
                    CultureInfo.CurrentCulture = requestCulture;
                    CultureInfo.CurrentUICulture = requestCulture;
                }

                if (await TryRejectInvalidImageSelectionAsync(context).ConfigureAwait(false))
                {
                    return;
                }

                await next(context).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (IsInvalidImageUploadError(context, ex))
            {
                if (context.Response.HasStarted)
                {
                    throw;
                }

                LogInvalidUploadDetails(context, ex);
                await WriteValidationProblemAsync(context, ex.Message).ConfigureAwait(false);
            }
            catch (CloudflareR2UserAlertException ex)
            {
                if (context.Response.HasStarted)
                {
                    throw;
                }

                LogStorageAlertDetails(context, ex);
                await WriteStorageProblemAsync(context, ex.Message).ConfigureAwait(false);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
                CultureInfo.CurrentUICulture = originalUiCulture;
            }
        }

        /// <summary>
        /// Rejects a temporary-file upload whose raster image cannot be decoded, with a localized validation problem response.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <returns><see langword="true"/> when the upload was rejected and the response written; otherwise <see langword="false"/>.</returns>
        private async Task<bool> TryRejectInvalidImageSelectionAsync(HttpContext context)
        {
            if (!IsTemporaryFileUploadRequest(context.Request))
            {
                return false;
            }

            IFormCollection form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            IFormFile? invalidFile = null;

            foreach (IFormFile file in form.Files.Where(RequiresImageSharpValidation))
            {
                await using Stream stream = file.OpenReadStream();
                try
                {
                    if (Image.DetectFormat(stream) == null)
                    {
                        invalidFile = file;
                        break;
                    }
                }
                catch (Exception ex) when (ex is UnknownImageFormatException || ex is InvalidImageContentException)
                {
                    invalidFile = file;
                    break;
                }
            }

            if (invalidFile is null)
            {
                return false;
            }

            string message = GetLocalizedMessage(CloudflareR2Localization.InvalidImageFileMessage, invalidFile.FileName);
            await WriteValidationProblemAsync(context, message).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Determines whether the request uploads a file binary to the Management API temporary-file endpoint.
        /// </summary>
        /// <param name="request">The current HTTP request.</param>
        /// <returns><see langword="true"/> for a form POST to the temporary-file endpoint; otherwise, <see langword="false"/>.</returns>
        internal static bool IsTemporaryFileUploadRequest(HttpRequest request) =>
            HttpMethods.IsPost(request.Method)
            && request.Path.StartsWithSegments(TemporaryFileUploadPath, StringComparison.OrdinalIgnoreCase)
            && request.HasFormContentType;

        /// <summary>
        /// Determines whether the request targets the Umbraco Management API.
        /// </summary>
        /// <param name="request">The current HTTP request.</param>
        /// <returns><see langword="true"/> for a Management API request; otherwise, <see langword="false"/>.</returns>
        internal static bool IsManagementApiRequest(HttpRequest request) =>
            request.Path.StartsWithSegments(ManagementApiPath, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Determines whether the file should be validated with ImageSharp.
        /// </summary>
        /// <param name="file">The uploaded file.</param>
        /// <returns><see langword="true"/> for a raster format decoded by the bundled ImageSharp decoders.</returns>
        private static bool RequiresImageSharpValidation(IFormFile file)
        {
            return ImageSharpValidationFileTypes.RequiresValidation(file.FileName, file.ContentType);
        }

        /// <summary>
        /// Writes an HTTP 400 validation problem response (RFC 9457) with the localized message.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="message">The localized message shown to the user.</param>
        /// <returns>A task that completes when the response has been written.</returns>
        private static async Task WriteValidationProblemAsync(HttpContext context, string message)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status400BadRequest;

            var problemDetails = new ValidationProblemDetails(new Dictionary<string, string[]>
            {
                ["file"] = [message]
            })
            {
                Title = GetLocalizedMessage(CloudflareR2Localization.FileValidationErrorTitle),
                Detail = message,
                Status = StatusCodes.Status400BadRequest
            };

            // The explicit content type is required: WriteAsJsonAsync otherwise replaces it with application/json.
            await context.Response.WriteAsJsonAsync(problemDetails, options: null, contentType: ProblemJsonContentType).ConfigureAwait(false);
        }

        /// <summary>
        /// Writes an HTTP 503 problem response (RFC 9457) with the localized storage message.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="message">The localized message shown to the user.</param>
        /// <returns>A task that completes when the response has been written.</returns>
        private static async Task WriteStorageProblemAsync(HttpContext context, string message)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;

            var problemDetails = new ProblemDetails
            {
                Title = GetLocalizedMessage(CloudflareR2Localization.StorageOperationFailedTitle),
                Detail = message,
                Status = StatusCodes.Status503ServiceUnavailable
            };

            // The explicit content type is required: WriteAsJsonAsync otherwise replaces it with application/json.
            await context.Response.WriteAsJsonAsync(problemDetails, options: null, contentType: ProblemJsonContentType).ConfigureAwait(false);
        }

        /// <summary>
        /// Gets a message in the current UI culture, which is the request culture for Management API requests.
        /// </summary>
        /// <param name="key">The resource key.</param>
        /// <param name="args">The values of the message placeholders.</param>
        /// <returns>The localized message.</returns>
        private static string GetLocalizedMessage(string key, params object?[] args) =>
            CloudflareR2Localization.GetMessage(key, CultureInfo.CurrentUICulture, args);

        /// <summary>
        /// Determines whether an exception raised by a Management API request is the rejection of an invalid image by
        /// <see cref="CloudflareR2FileSystem"/>.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="exception">The exception to inspect.</param>
        /// <returns><see langword="true"/> when the exception reports invalid image content.</returns>
        private static bool IsInvalidImageUploadError(HttpContext context, InvalidOperationException exception)
        {
            if (!IsManagementApiRequest(context.Request))
            {
                return false;
            }

            if (exception.InnerException is UnknownImageFormatException || exception.InnerException is InvalidImageContentException)
            {
                return true;
            }

            return exception.StackTrace?.Contains("CloudflareR2FileSystem.ValidateImageIfNeeded", StringComparison.Ordinal) == true;
        }

        /// <summary>
        /// Logs a rejected upload with the request trace identifier and the technical cause, without personal data.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="exception">The rejection.</param>
        private void LogInvalidUploadDetails(HttpContext context, InvalidOperationException exception)
        {
            HttpRequest request = context.Request;

            _logger.LogWarning(exception,
                "{LogPrefix} Invalid media upload rejected. TraceId={TraceId}; Method={Method}; Path={Path}; ContentType={ContentType}; ExceptionType={ExceptionType}; InnerExceptionType={InnerExceptionType}; InnerExceptionMessage={InnerExceptionMessage}",
                LogPrefix,
                context.TraceIdentifier,
                request.Method,
                request.Path.Value,
                request.ContentType ?? "none",
                exception.GetType().FullName,
                exception.InnerException?.GetType().FullName ?? "none",
                exception.InnerException?.Message ?? "none");
        }

        /// <summary>
        /// Logs a failed storage operation with the request trace identifier and the root cause, without personal data.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="exception">The storage failure.</param>
        private void LogStorageAlertDetails(HttpContext context, CloudflareR2UserAlertException exception)
        {
            HttpRequest request = context.Request;
            Exception rootException = exception.GetBaseException();

            _logger.LogError(exception.InnerException ?? exception,
                "{LogPrefix} Media storage operation failed. TraceId={TraceId}; Method={Method}; Path={Path}; ContentType={ContentType}; RootExceptionType={RootExceptionType}; RootExceptionMessage={RootExceptionMessage}; UserAlertMessage={UserAlertMessage}",
                LogPrefix,
                context.TraceIdentifier,
                request.Method,
                request.Path.Value,
                request.ContentType ?? "none",
                rootException.GetType().FullName ?? "none",
                rootException.Message,
                exception.Message);
        }
    }
}
