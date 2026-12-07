# Architecture

## Overview

`AF.Umbraco.Cloudflare.R2.Media.Storage` replaces Umbraco Media filesystem operations with a Cloudflare R2-backed implementation and integrates ImageSharp with an R2 cache layer.

Core goals:

- Store media assets in R2.
- Serve `/media/*` from R2 through the Umbraco media path.
- Cache transformed images for ImageSharp requests in R2, with an optional mirrored copy of supported uploaded images.
- Keep upload validation and error reporting user-friendly and localized.

Compatibility validation hosts:

- `src/Umbraco.Cms.15.x` (`net9.0`, `net10.0`)
- `src/Umbraco.Cms.16.x` (`net9.0`, `net10.0`)
- `src/Umbraco.Cms.17.x` (`net10.0`)
- `src/Umbraco.Cms.18.x` (`net10.0`)

## High-level flow

1. Umbraco bootstraps and `CloudflareR2Composer` registers services automatically after Umbraco's `ImageSharpComposer` has configured the default image pipeline.
2. `AddCloudflareR2MediaFileSystem()` is invoked by the composer (no `Program.cs` changes required).
3. `CloudflareR2StartupConnectivityHostedService` validates R2 connectivity with a single-key object listing and blocks boot on failure; `CloudflareR2CacheRetentionHostedService` starts the background cache cleanup.
4. `UseCloudflareR2MediaFileSystem()` is applied by the composer via pipeline filters.
5. Original media requests with no recognized ImageSharp commands are served directly from R2, including URLs that contain only unrelated parameters such as Umbraco's cache-busting `v` value.
6. Media write/read operations flow through `CloudflareR2FileSystem`.
7. ImageSharp requests (`?width=...`) use:
   - `CloudflareR2FileSystemImageProvider`, registered ahead of Umbraco's catch-all web-root provider, for a per-object metadata lookup and source resolution; missing keys continue through the pipeline for 404 handling.
   - `CloudflareR2MediaImageResolver` to reuse the provider metadata response and open the source stream without duplicate HEAD requests.
   - `CloudflareR2FileSystemImageCache` for cache persistence in R2.
8. Cache key grouping is produced by `CloudflareR2ScopedCacheHash`.

## Components

### Composition and registration

- `CloudflareR2Composer`
- `CloudflareR2StartupConnectivityHostedService`
- `CloudflareR2CacheRetentionHostedService`
- `CloudflareR2FileSystemExtensions`
- `CloudflareR2MediaFileSystemExtensions`

Responsibilities:

- Bind options from configuration.
- Register the package-owned R2 client (`CloudflareR2ClientFactory`) as a keyed `IAmazonS3` service bound to the account endpoint `https://<AccountId>.r2.cloudflarestorage.com`.
- Validate R2 connectivity at startup and stop application boot on failure.
- Remove expired cache objects in the background, on the scheduling server only.
- Expose the smoke endpoints only in the `Development` environment when `AF_SMOKE_TESTS=1`.
- Register filesystem, middleware, image provider, and image cache.
- Replace Umbraco media filesystem with R2-backed implementation.
- Keep hosts neutral (no manual `Program.cs` registration required).

### I/O layer

- `ICloudflareR2FileSystem`
- `ICloudflareR2FileSystemProvider`
- `CloudflareR2FileSystemProvider`
- `CloudflareR2FileSystem`
- `ImageSharpValidationFileTypes`

Responsibilities:

- Resolve virtual paths into R2 object keys.
- Upload/download/delete/list operations: seekable uploads are streamed without a copy, uploads from `MultipartUploadThresholdMegabytes` use the multipart API, and reads and non-seekable uploads are buffered in memory up to `MemoryBufferThresholdMegabytes` and in a self-deleting temporary file beyond it.
- Bridge asynchronous AWS SDK operations into Umbraco's synchronous `IFileSystem` contract inside the shared exception-mapping boundary.
- Translate R2 HTTP 404 responses to `FileNotFoundException` while preserving authorization failures.
- Validate supported raster image payloads before write.
- Bypass ImageSharp validation for image formats that are not decoded by the bundled decoders, including SVG.
- Cache maintenance on media delete (mirrored cache + transformed cache paths), always under the configured cache prefix.

### HTTP middleware

- `CloudflareR2FileSystemMiddleware`
- `CloudflareR2UploadValidationExceptionMiddleware`

Responsibilities:

- Serve media responses from R2 with range and conditional support, using the configured `Cache-Control` max-age.
- Strip unregistered ImageSharp commands before routing, so unrelated query parameters do not prevent direct R2 delivery and registered custom commands still reach ImageSharp.
- Reject malformed raster images posted to the Management API `temporary-file` endpoint, convert malformed raster upload failures into localized `400` problem responses, and convert R2 storage failures into localized `503` problem responses (`application/problem+json`).
- Apply the request culture to the thread only for Management API requests.
- Reuse the shared ImageSharp validation format rule so middleware and filesystem behavior stay consistent.

### Imaging layer

- `CloudflareR2FileSystemImageProvider`
- `CloudflareR2MediaImageResolver`
- `CloudflareR2FileSystemImageCache`
- `CloudflareR2ScopedCacheHash`

Responsibilities:

- Resolve source media streams for ImageSharp with one per-object metadata lookup.
- Return no resolver for missing R2 keys so the remaining middleware pipeline can produce HTTP 404.
- Reuse resolved metadata and avoid redundant bucket and metadata requests.
- Persist transformed images in R2 cache.

## Storage layout in R2

- Original media: `media/{path...}` by default, or `{MediaBucketPrefix}/{path...}` when configured.
- Mirrored media cache, when `MirroredCacheEnabled` is `true`: `cache/{path...}` by default, or `{CacheBucketPrefix}/{path...}` when configured (supported images only).
- Image cache: `cache/{path...}` by default, or `{CacheBucketPrefix}/{path...}` when configured.
- For ease of management, the cache folder replicates the media folder hierarchy, ensuring a one-to-one correspondence between each media folder and its cache folder.

## Retention strategy

Retention runs in `CloudflareR2CacheRetentionHostedService`, a background service independent of media requests:

- The service runs the sweep only when the Umbraco server role is `Single` or `SchedulingPublisher`, so a load-balanced setup cleans the shared bucket once.
- The first sweep starts `StartupDelaySeconds` after startup; settings are read again before every sweep.
- If disabled: no automatic cleanup.
- If enabled: objects under the cache prefix older than `NumberOfDays` are deleted every `SweepIntervalHours`, in batches of at most 1000 keys (the S3 API limit).
- If test mode enabled: overrides normal mode and uses fast sweep/max-age values.
- Each listing page is deleted before the next page is requested, so memory use does not grow with the size of the cache; keys that R2 reports in `DeleteErrors` are logged as a warning and retried at the next sweep.
- A failed sweep, including an R2 timeout or a cancelled AWS request, is logged as a warning and retried at the next interval; only the host shutdown ends the loop.
- Long sweep intervals are awaited in chunks shorter than the `Task.Delay` limit of about 49.7 days.

## Localization strategy

User-facing messages are read by `CloudflareR2Localization`, shared by the filesystem, the image cache and the upload validation middleware.

The request culture is resolved in this order: the `X-UI-Culture`, `X-UICulture`, `X-Umbraco-Culture` and `X-UMB-Culture` headers, the culture claims of the signed-in user, the language of the backoffice user, the ASP.NET Core request localization feature and the `Accept-Language` header by quality. Without a request culture, the current UI culture is used.

RESX resources follow the standard `ResourceManager` fallback:

1. Specific culture (for example `it-CH`), when a resource exists for it.
2. Neutral culture (`it`, `fr`, `es`, `de`, `da`).
3. Default resource (`CloudflareR2FileSystem.resx`, English).

A malformed message template never throws: the arguments are appended to the text instead.

---
Current documentation: see also [Development](DEVELOPMENT.md) and [Project structure](PROJECT_STRUCTURE.md).
