using Amazon.Runtime;
using Amazon.Runtime.Internal;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using SixLabors.ImageSharp.Web;
using SixLabors.ImageSharp.Web.Commands;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Umbraco.Cms.Core.Hosting;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Middlewares
{
    /// <summary>
    /// Serves media requests directly from Cloudflare R2 and applies HTTP cache, conditional and range semantics
    /// (RFC 9110 sections 13 and 14).
    /// </summary>
    /// <remarks>
    /// Requests that carry ImageSharp commands are passed to the next middleware, which renders and caches the transformed image.
    /// The settings are refreshed when the named options change; the change subscription is released by <see cref="Dispose()"/>.
    /// </remarks>
    public class CloudflareR2FileSystemMiddleware : IMiddleware, IDisposable
    {
        /// <summary>
        /// Line terminator required by HTTP between multipart headers and parts.
        /// </summary>
        private const string CrLf = "\r\n";
        /// <summary>
        /// The only range unit supported by HTTP and by R2.
        /// </summary>
        private const string BytesRangeUnit = "bytes";
        /// <summary>
        /// Error code returned by S3-compatible services when a conditional request is not met with HTTP 412.
        /// </summary>
        private const string PreconditionFailedErrorCode = "PreconditionFailed";
        /// <summary>
        /// Error code returned by S3-compatible services when a conditional request is not met with HTTP 304.
        /// </summary>
        private const string NotModifiedErrorCode = "NotModified";

        /// <summary>
        /// Name of the R2 filesystem configuration served by this middleware.
        /// </summary>
        private readonly string _name;
        /// <summary>
        /// The R2 client used to read object metadata and content.
        /// </summary>
        private readonly IAmazonS3 _s3Client;
        /// <summary>
        /// Parses ImageSharp processing commands from the current request.
        /// </summary>
        private readonly IRequestParser _requestParser;
        /// <summary>
        /// Removes the request commands that no registered ImageSharp processor handles.
        /// </summary>
        private readonly RequestAuthorizationUtilities _requestAuthorizationUtilities;
        /// <summary>
        /// The hosting environment used to resolve the media virtual path.
        /// </summary>
        private readonly IHostingEnvironment _hostingEnvironment;
        /// <summary>
        /// The subscription to option changes, released when the middleware is disposed.
        /// </summary>
        private readonly IDisposable? _optionsChangeSubscription;
        /// <summary>
        /// The current delivery settings; replaced as a whole when the options change, so a request always reads a
        /// consistent set of values.
        /// </summary>
        private volatile DeliverySettings _settings;
        /// <summary>
        /// Whether <see cref="Dispose()"/> has run.
        /// </summary>
        private bool _disposed;

        /// <summary>
        /// Initializes the middleware for the media filesystem.
        /// </summary>
        /// <param name="options">The R2 file-system options.</param>
        /// <param name="hostingEnvironment">The Umbraco hosting environment.</param>
        /// <param name="s3Client">The R2 client used to retrieve media.</param>
        /// <param name="requestParser">The ImageSharp command parser.</param>
        /// <param name="requestAuthorizationUtilities">The utilities configured with the registered ImageSharp processors.</param>
        /// <exception cref="ArgumentNullException">A parameter is null.</exception>
        public CloudflareR2FileSystemMiddleware(IOptionsMonitor<CloudflareR2FileSystemOptions> options, IHostingEnvironment hostingEnvironment, [FromKeyedServices(CloudflareR2ClientFactory.ServiceKey)] IAmazonS3 s3Client, IRequestParser requestParser, RequestAuthorizationUtilities requestAuthorizationUtilities)
            : this(CloudflareR2FileSystemOptions.MediaFileSystemName, options, hostingEnvironment, s3Client, requestParser, requestAuthorizationUtilities)
        { }

        /// <summary>
        /// Initializes the middleware for a named R2 filesystem configuration.
        /// </summary>
        /// <param name="name">The R2 configuration name.</param>
        /// <param name="options">The R2 file-system options.</param>
        /// <param name="hostingEnvironment">The Umbraco hosting environment.</param>
        /// <param name="s3Client">The R2 client used to retrieve media.</param>
        /// <param name="requestParser">The ImageSharp command parser.</param>
        /// <param name="requestAuthorizationUtilities">The utilities configured with the registered ImageSharp processors.</param>
        /// <exception cref="ArgumentNullException">A parameter is null.</exception>
        protected CloudflareR2FileSystemMiddleware(string name, IOptionsMonitor<CloudflareR2FileSystemOptions> options, IHostingEnvironment hostingEnvironment, IAmazonS3 s3Client, IRequestParser requestParser, RequestAuthorizationUtilities requestAuthorizationUtilities)
        {
            ArgumentNullException.ThrowIfNull(options);

            _name = name ?? throw new ArgumentNullException(nameof(name));
            _hostingEnvironment = hostingEnvironment ?? throw new ArgumentNullException(nameof(hostingEnvironment));
            _s3Client = s3Client ?? throw new ArgumentNullException(nameof(s3Client));
            _requestParser = requestParser ?? throw new ArgumentNullException(nameof(requestParser));
            _requestAuthorizationUtilities = requestAuthorizationUtilities ?? throw new ArgumentNullException(nameof(requestAuthorizationUtilities));

            _settings = DeliverySettings.From(options.Get(name), hostingEnvironment);
            _optionsChangeSubscription = options.OnChange(OptionsOnChange);
        }

        /// <summary>
        /// Invokes the middleware pipeline for the current request.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="next">The next middleware, invoked for requests outside the media path, with ImageSharp commands or for
        /// missing objects.</param>
        /// <returns>A task that completes when the response has been written or the next middleware has run.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> or <paramref name="next"/> is null.</exception>
        public Task InvokeAsync(HttpContext context, RequestDelegate next)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(next);

            return HandleRequestAsync(context, next);
        }

        /// <summary>
        /// Releases the subscription to option changes.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the subscription to option changes.
        /// </summary>
        /// <param name="disposing"><see langword="true"/> when called from <see cref="Dispose()"/>.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            if (disposing)
            {
                _optionsChangeSubscription?.Dispose();
            }

            _disposed = true;
        }

        /// <summary>
        /// Serves the R2 object that matches the request path, or passes the request to the next middleware.
        /// </summary>
        /// <param name="context">The current HTTP context.</param>
        /// <param name="next">The next middleware.</param>
        /// <returns>A task that completes when the request has been handled.</returns>
        private async Task HandleRequestAsync(HttpContext context, RequestDelegate next)
        {
            DeliverySettings settings = _settings;
            HttpRequest request = context.Request;
            HttpResponse response = context.Response;
            CancellationToken requestAborted = context.RequestAborted;

            if (!request.Path.StartsWithSegments(settings.RootPath, StringComparison.OrdinalIgnoreCase))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            CommandCollection commands = _requestParser.ParseRequestCommands(context);
            _requestAuthorizationUtilities.StripUnknownCommands(commands);
            if (commands.Count > 0)
            {
                // The ImageSharp middleware registered at the same pipeline stage handles requests containing
                // recognized commands. Unrelated parameters, such as Umbraco's "v" value, must not prevent
                // this middleware from serving the original media file from R2.
                await next(context).ConfigureAwait(false);
                return;
            }

            string requestPath = request.Path.Value ?? string.Empty;
            string containerPath = $"{settings.ContainerRootPath.TrimEnd('/')}/{requestPath[settings.RootPath.Length..].TrimStart('/')}";
            GetObjectMetadataRequest metadataRequest = GetAccessCondition(request, containerPath, settings.BucketName);

            GetObjectMetadataResponse objectProperties;
            try
            {
                objectProperties = await _s3Client.GetObjectMetadataAsync(metadataRequest, requestAborted).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The bucket or object does not exist: let the next middleware handle the request.
                await next(context).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (TryGetConditionalStatusCode(ex, out int conditionalStatusCode))
            {
                // R2 evaluated a conditional header: 304 when the client copy is still current, 412 when
                // If-Unmodified-Since is not met.
                response.StatusCode = conditionalStatusCode;
                return;
            }
            catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
            {
                // The client aborted the request before it completed: nothing to send.
                return;
            }

            long length = objectProperties.ContentLength;
            ResponseHeaders responseHeaders = response.GetTypedHeaders();
            responseHeaders.CacheControl = new CacheControlHeaderValue
            {
                Public = true,
                MustRevalidate = true,
                MaxAge = settings.MaxAge,
            };
            responseHeaders.LastModified = objectProperties.LastModified;
            responseHeaders.ETag = new EntityTagHeaderValue(objectProperties.ETag);
            responseHeaders.Append(HeaderNames.Vary, "Accept-Encoding");
            responseHeaders.Append(HeaderNames.AcceptRanges, BytesRangeUnit);

            RequestHeaders requestHeaders = request.GetTypedHeaders();
            RangeHeaderValue? rangeHeader = requestHeaders.Range;

            // A Range header with another unit is ignored (RFC 9110 section 14.2), and a Range request whose If-Range
            // validator no longer matches the object receives the complete current representation, so the client never
            // combines bytes from two different versions.
            if (rangeHeader != null
                && string.Equals(rangeHeader.Unit.Value, BytesRangeUnit, StringComparison.OrdinalIgnoreCase)
                && IsIfRangeSatisfied(requestHeaders.IfRange, objectProperties))
            {
                IReadOnlyList<ByteRange> ranges = ResolveRanges(rangeHeader.Ranges, length);
                if (ranges.Count == 0)
                {
                    response.Clear();
                    response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                    responseHeaders.ContentRange = new ContentRangeHeaderValue(length);
                    return;
                }

                if (ranges.Count == 1)
                {
                    ByteRange range = ranges[0];
                    response.StatusCode = StatusCodes.Status206PartialContent;
                    response.ContentType = objectProperties.Headers.ContentType;
                    responseHeaders.ContentLength = range.End - range.Start + 1;
                    responseHeaders.ContentRange = new ContentRangeHeaderValue(range.Start, range.End, length);

                    await DownloadRangeToStreamAsync(_s3Client, response.Body, range, settings.BucketName, containerPath, requestAborted).ConfigureAwait(false);
                    return;
                }

                await WriteMultipartRangesAsync(response, objectProperties, ranges, settings.BucketName, containerPath, requestAborted).ConfigureAwait(false);
                return;
            }

            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = objectProperties.Headers.ContentType;
            responseHeaders.ContentLength = length;

            try
            {
                await response.StartAsync(requestAborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
            {
                return;
            }

            // An empty object has no byte to download.
            if (length > 0)
            {
                await DownloadRangeToStreamAsync(_s3Client, response.Body, new ByteRange(0L, length - 1), settings.BucketName, containerPath, requestAborted).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Writes a <c>multipart/byteranges</c> response with one part per range (RFC 9110 section 14.6).
        /// </summary>
        /// <param name="response">The response to write.</param>
        /// <param name="objectProperties">The metadata of the R2 object.</param>
        /// <param name="ranges">The resolved, satisfiable ranges.</param>
        /// <param name="bucketName">The R2 bucket name.</param>
        /// <param name="key">The R2 object key.</param>
        /// <param name="cancellationToken">The token signalled when the client aborts the request.</param>
        /// <returns>A task that completes when every part has been written or the request was aborted.</returns>
        private async Task WriteMultipartRangesAsync(HttpResponse response, GetObjectMetadataResponse objectProperties,
            IReadOnlyList<ByteRange> ranges, string bucketName, string key, CancellationToken cancellationToken)
        {
            string boundary = Guid.NewGuid().ToString("N");
            response.StatusCode = StatusCodes.Status206PartialContent;
            response.ContentType = $"multipart/byteranges; boundary={boundary}";

            try
            {
                foreach (ByteRange range in ranges)
                {
                    var contentRange = new ContentRangeHeaderValue(range.Start, range.End, objectProperties.ContentLength);

                    await response.WriteAsync(
                        $"--{boundary}{CrLf}"
                        + $"{HeaderNames.ContentType}: {objectProperties.Headers.ContentType}{CrLf}"
                        + $"{HeaderNames.ContentRange}: {contentRange}{CrLf}{CrLf}", cancellationToken).ConfigureAwait(false);

                    await DownloadRangeToStreamAsync(_s3Client, response.Body, range, bucketName, key, cancellationToken).ConfigureAwait(false);
                    await response.WriteAsync(CrLf, cancellationToken).ConfigureAwait(false);
                }

                await response.WriteAsync($"--{boundary}--{CrLf}", cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The client aborted the request: the remaining parts are not needed.
            }
        }

        /// <summary>
        /// Builds the R2 metadata request and translates the client conditional headers that R2 evaluates.
        /// </summary>
        /// <param name="request">The current HTTP request.</param>
        /// <param name="key">The R2 object key.</param>
        /// <param name="bucketName">The R2 bucket name.</param>
        /// <returns>The metadata request, with at most one R2 condition.</returns>
        /// <remarks>
        /// Without a <c>Range</c> header, <c>If-None-Match</c> takes precedence over <c>If-Modified-Since</c>.
        /// With a <c>Range</c> header, only <c>If-Unmodified-Since</c> is forwarded; <c>If-Range</c> is evaluated
        /// locally by <see cref="IsIfRangeSatisfied"/> after the metadata is read. Dates that cannot be parsed
        /// are ignored, as required by RFC 9110, instead of failing the request.
        /// </remarks>
        internal static GetObjectMetadataRequest GetAccessCondition(HttpRequest request, string key, string bucketName)
        {
            var getObjectMetadataRequest = new GetObjectMetadataRequest
            {
                Key = key,
                BucketName = bucketName
            };

            RequestHeaders headers = request.GetTypedHeaders();

            if (string.IsNullOrEmpty(request.Headers.Range))
            {
                string? ifNoneMatch = request.Headers.IfNoneMatch;
                if (!string.IsNullOrEmpty(ifNoneMatch))
                {
                    getObjectMetadataRequest.EtagToNotMatch = ifNoneMatch;
                    return getObjectMetadataRequest;
                }

                DateTimeOffset? ifModifiedSince = headers.IfModifiedSince;
                if (ifModifiedSince.HasValue)
                {
                    getObjectMetadataRequest.ModifiedSinceDate = ifModifiedSince.Value.UtcDateTime;
                }

                return getObjectMetadataRequest;
            }

            DateTimeOffset? ifUnmodifiedSince = headers.IfUnmodifiedSince;
            if (ifUnmodifiedSince.HasValue)
            {
                getObjectMetadataRequest.UnmodifiedSinceDate = ifUnmodifiedSince.Value.UtcDateTime;
            }

            return getObjectMetadataRequest;
        }

        /// <summary>
        /// Determines whether an exception reports a conditional request that R2 did not satisfy, and the status code to return.
        /// </summary>
        /// <param name="exception">The exception thrown by the metadata request; inner exceptions are inspected too.</param>
        /// <param name="statusCode">HTTP 304 or HTTP 412 when the method returns <see langword="true"/>.</param>
        /// <returns>
        /// <see langword="true"/> when the exception, or one of its inner exceptions, carries HTTP status 304 or 412, or the
        /// S3 error code <c>NotModified</c> or <c>PreconditionFailed</c>; otherwise <see langword="false"/>.
        /// </returns>
        /// <remarks>
        /// A HEAD response has no body, so the AWS SDK may report it with the HTTP status only, either as an
        /// <see cref="AmazonServiceException"/> or as the <see cref="HttpErrorResponseException"/> it wraps.
        /// </remarks>
        internal static bool TryGetConditionalStatusCode(Exception exception, out int statusCode)
        {
            for (Exception? current = exception; current != null; current = current.InnerException)
            {
                HttpStatusCode? httpStatus = current switch
                {
                    AmazonServiceException serviceException => serviceException.StatusCode,
                    HttpErrorResponseException responseException => responseException.Response?.StatusCode,
                    _ => null
                };

                string? errorCode = (current as AmazonServiceException)?.ErrorCode;

                if (httpStatus == HttpStatusCode.NotModified
                    || string.Equals(errorCode, NotModifiedErrorCode, StringComparison.Ordinal))
                {
                    statusCode = StatusCodes.Status304NotModified;
                    return true;
                }

                if (httpStatus == HttpStatusCode.PreconditionFailed
                    || string.Equals(errorCode, PreconditionFailedErrorCode, StringComparison.Ordinal))
                {
                    statusCode = StatusCodes.Status412PreconditionFailed;
                    return true;
                }
            }

            statusCode = 0;
            return false;
        }

        /// <summary>
        /// Evaluates the <c>If-Range</c> validator against the current R2 object, following RFC 9110 section 13.1.5.
        /// </summary>
        /// <param name="ifRange">The parsed <c>If-Range</c> header, or <c>null</c> when the request does not send it.</param>
        /// <param name="properties">The metadata of the current R2 object.</param>
        /// <returns>
        /// <c>true</c> when the header is absent or its validator matches the object, so the requested ranges can be served;
        /// <c>false</c> when the complete object must be returned instead. An entity tag matches only with strong comparison;
        /// a date matches only when it equals the object last-modified time at one-second precision.
        /// </returns>
        internal static bool IsIfRangeSatisfied(RangeConditionHeaderValue? ifRange, GetObjectMetadataResponse properties)
        {
            if (ifRange == null)
            {
                return true;
            }

            if (ifRange.EntityTag != null)
            {
                return !ifRange.EntityTag.IsWeak
                    && EntityTagHeaderValue.TryParse(properties.ETag, out EntityTagHeaderValue? currentEntityTag)
                    && ifRange.EntityTag.Compare(currentEntityTag, useStrongComparison: true);
            }

            if (ifRange.LastModified.HasValue && properties.LastModified.HasValue)
            {
                DateTimeOffset lastModified = properties.LastModified.Value;
                return ifRange.LastModified.Value.ToUnixTimeSeconds() == lastModified.ToUnixTimeSeconds();
            }

            return false;
        }

        /// <summary>
        /// Resolves the requested byte ranges into inclusive bounds within the object, following RFC 9110 section 14.1.
        /// </summary>
        /// <param name="ranges">The ranges parsed from the <c>Range</c> header.</param>
        /// <param name="length">The object length in bytes.</param>
        /// <returns>
        /// The satisfiable ranges, in request order. A range that starts at or beyond the end of the object, and a suffix
        /// range of zero bytes, are unsatisfiable and omitted; a last position beyond the end is reduced to the last byte;
        /// a suffix longer than the object selects the whole object. An empty object has no satisfiable range.
        /// </returns>
        internal static IReadOnlyList<ByteRange> ResolveRanges(ICollection<RangeItemHeaderValue> ranges, long length)
        {
            var resolved = new List<ByteRange>(ranges.Count);
            if (length <= 0)
            {
                return resolved;
            }

            long lastByte = length - 1;
            foreach (RangeItemHeaderValue range in ranges)
            {
                if (range.From.HasValue)
                {
                    long from = range.From.Value;
                    if (from > lastByte)
                    {
                        continue;
                    }

                    resolved.Add(new ByteRange(from, range.To.HasValue ? Math.Min(range.To.Value, lastByte) : lastByte));
                }
                else if (range.To is long suffixLength && suffixLength > 0)
                {
                    resolved.Add(new ByteRange(Math.Max(length - suffixLength, 0L), lastByte));
                }
            }

            return resolved;
        }

        /// <summary>
        /// Copies an inclusive byte range of an R2 object to the output stream; an aborted request stops the copy silently.
        /// </summary>
        /// <param name="s3Client">The R2 client.</param>
        /// <param name="outputStream">The stream that receives the bytes.</param>
        /// <param name="range">The inclusive range to copy.</param>
        /// <param name="bucketName">The R2 bucket name.</param>
        /// <param name="key">The R2 object key.</param>
        /// <param name="cancellationToken">The token signalled when the client aborts the request.</param>
        /// <returns>A task that completes when the range has been copied or the request was aborted.</returns>
        private static async Task DownloadRangeToStreamAsync(IAmazonS3 s3Client, Stream outputStream, ByteRange range,
            string bucketName, string key, CancellationToken cancellationToken)
        {
            try
            {
                GetObjectRequest request = new()
                {
                    BucketName = bucketName,
                    Key = key,
                    ByteRange = range
                };

                // Disposing the response releases the underlying HTTP connection to R2 as soon as the copy completes.
                using GetObjectResponse response = await s3Client.GetObjectAsync(request, cancellationToken).ConfigureAwait(false);
                await response.ResponseStream.CopyToAsync(outputStream, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The client aborted the request before the copy completed: nothing else to send.
            }
        }

        /// <summary>
        /// Replaces the delivery settings when the options of this filesystem change.
        /// </summary>
        /// <param name="options">The new options.</param>
        /// <param name="name">The name of the changed options.</param>
        private void OptionsOnChange(CloudflareR2FileSystemOptions options, string? name)
        {
            if (!string.Equals(name, _name, StringComparison.Ordinal)) return;

            _settings = DeliverySettings.From(options, _hostingEnvironment);
        }

        /// <summary>
        /// Converts the configured <c>Cache-Control</c> max-age into a time span; negative values are treated as zero.
        /// </summary>
        /// <param name="options">The R2 filesystem options.</param>
        /// <returns>The max-age to send with delivered media.</returns>
        internal static TimeSpan GetMaxAge(CloudflareR2FileSystemOptions options) =>
            TimeSpan.FromSeconds(Math.Max(options.CacheControlMaxAgeSeconds, 0));

        /// <summary>
        /// Settings that the middleware reads for every request, derived from the filesystem options.
        /// </summary>
        /// <param name="RootPath">The absolute media virtual path, for example <c>/media</c>.</param>
        /// <param name="ContainerRootPath">The normalized media key prefix in the bucket.</param>
        /// <param name="BucketName">The R2 bucket name.</param>
        /// <param name="MaxAge">The <c>Cache-Control</c> max-age of delivered media.</param>
        private sealed record DeliverySettings(string RootPath, string ContainerRootPath, string BucketName, TimeSpan MaxAge)
        {
            /// <summary>
            /// Builds the settings from the filesystem options.
            /// </summary>
            /// <param name="options">The filesystem options.</param>
            /// <param name="hostingEnvironment">The hosting environment used to resolve the virtual path.</param>
            /// <returns>The delivery settings.</returns>
            internal static DeliverySettings From(CloudflareR2FileSystemOptions options, IHostingEnvironment hostingEnvironment) =>
                new(
                    hostingEnvironment.ToAbsolute(options.VirtualPath),
                    CloudflareR2FileSystemOptions.NormalizeBucketPrefix(options.MediaBucketPrefix, CloudflareR2FileSystemOptions.DefaultMediaBucketPrefix),
                    options.BucketName,
                    GetMaxAge(options));
        }
    }
}
