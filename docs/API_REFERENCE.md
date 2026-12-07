# API Reference
_Last updated: 2026-12-07_

## Package surface
The package exposes Umbraco-integrated filesystem behavior through its R2 filesystem implementation and registers the required services and middleware automatically.

## Configuration contracts
- `CloudflareR2ConnectionOptions`: R2 account, endpoint, and API token (`AccountId`, `Jurisdiction`, `Endpoint`, `AccessKeyId`, `SecretAccessKey`), bound from the root `CloudflareR2` section (`CloudflareR2ConnectionOptions.SectionName`) and validated with data annotations at startup. It is shared by every named filesystem and by the ImageSharp cache. `ResolveServiceUrl()` returns `Endpoint` when set, otherwise the URL built by `CloudflareR2FileSystemOptions.BuildServiceUrl(accountId, jurisdiction)`.
- `CloudflareR2FileSystemOptions`: named filesystem settings (`BucketName`, `MediaBucketPrefix`, `CacheBucketPrefix`, `CacheRetention`, `CacheControlMaxAgeSeconds`, `MultipartUploadThresholdMegabytes`, `MemoryBufferThresholdMegabytes`, `MirroredCacheEnabled`, `StartupConnectivityCheckEnabled`), bound from `Umbraco:Storage:CloudflareR2:{name}`; the media filesystem uses the name `Media`. It implements `IValidatableObject`, so the nested `CacheRetention` values are validated too, at startup.
- `CloudflareR2ClientFactory.CreateClient(CloudflareR2ConnectionOptions)`: creates the R2 client registered as the keyed `IAmazonS3` service `CloudflareR2ClientFactory.ServiceKey`.

## HTTP endpoints and responses
| Endpoint | Availability | Responses |
|---|---|---|
| `GET /media/...` | Always | Media served from R2 with `Cache-Control` and `Accept-Ranges: bytes`, conditional (`304`, `412`) and range support following RFC 9110: `206` for satisfiable ranges (an end beyond the object is reduced to the last byte, a suffix longer than the object selects the whole object), `416` with `Content-Range: bytes */{length}` when no range is satisfiable, and the complete object for a unit other than `bytes`. Requests with registered ImageSharp commands are passed to ImageSharp. |
| `POST /umbraco/management/api/v1/temporary-file` (Umbraco) | Always | Malformed raster images are rejected with a localized `400` `application/problem+json` response; R2 storage failures return a localized `503` `application/problem+json` response. |
| `GET /smoke/health` | `AF_SMOKE_TESTS=1` and `Development` only | `200` with `{"status":"ok"}`. |
| `POST /smoke/media-upload` | `AF_SMOKE_TESTS=1` and `Development` only | `401` for anonymous requests, without writing to R2; for an authenticated user or a backoffice sign-in cookie, `200` with `{"status":"ok","content":"smoke-upload"}`, or `500` on failure. |

## Extension points
- `ICloudflareR2FileSystem` adds `ResolveBucketPath(path, isDir)` to Umbraco's `IFileSystem`.
- `CloudflareR2FileSystemMiddleware`, `CloudflareR2FileSystemImageProvider` and `CloudflareR2FileSystemImageCache` have a public constructor for the `Media` filesystem and a protected constructor that takes the filesystem name. They implement `IDisposable` and release their subscription to option changes; the image cache also disposes the R2 client of a replaced bucket.
- `CloudflareR2FileSystem` and `CloudflareR2ScopedCacheHash` are sealed.

## Main runtime responsibilities
- Handle stream upload to R2 for media files.
- Resolve and read media streams from R2.
- Map missing R2 objects to filesystem not-found behavior while preserving authorization failures.
- Route original and transformed media requests between the R2 delivery middleware and ImageSharp.
- Create transformed caches, and mirrored copies when `MirroredCacheEnabled` is `true`, only for supported image formats.
- Validate supported raster uploads and return localized validation errors.

## Internal behavior notes
- Non-image cache generation is currently disabled.
- Image cache supports common formats except `bmp`, `tif`, and `tiff`.
- `ICloudflareR2FileSystem` remains synchronous because it implements Umbraco's filesystem contract; AWS task completion and exception translation are contained inside the shared operation boundary.
- `CloudflareR2FileSystemImageProvider` performs the source-object metadata request and passes the result to `CloudflareR2MediaImageResolver`, preventing duplicate metadata reads.
- `CloudflareR2FileSystemMiddleware` passes requests containing recognized ImageSharp commands to the next middleware. Query parameters unrelated to ImageSharp do not stop direct delivery of the original R2 object.
