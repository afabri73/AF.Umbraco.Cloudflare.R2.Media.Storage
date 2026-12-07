# Testing

## Goal

The testing strategy covers three levels:

- package unit tests;
- local Umbraco hosts for `15.x`, `16.x`, `17.x`, and `18.x` compatibility;
- optional smoke endpoints for startup, R2 configuration, and media upload validation.

## Unit Tests

The `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests` project contains focused xUnit tests for shared package rules.

Command:

```bash
dotnet test src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests.csproj
```

### Image Validation Regression

The `ImageSharpValidationFileTypesTests` class verifies that:

- a `.svg` file with `image/svg+xml` or `image/svg` content type is not passed to ImageSharp validation;
- a `.png` file still requires ImageSharp validation;
- invalid content declared as PNG is rejected by ImageSharp.

This coverage matters because the same rule is used in two paths:

- Management API upload validation middleware;
- internal filesystem validation before storage in R2.

### ImageSharp Delivery and Cache Regression

The `CloudflareR2FileSystemMiddlewareImageSharpTests` class runs on .NET 9 and .NET 10. It verifies routing for recognized ImageSharp commands, including requests that also contain unrelated parameters, and direct R2 delivery when only parameters such as Umbraco's `v` value remain. Coverage includes dependency-injection activation, the legacy public and protected constructors, complete R2 responses, and commands declared by custom processors. The R2 middleware does not invoke `OnParseCommandsAsync` early; the callback remains exclusively managed by ImageSharp to avoid duplicate invocations. R2 cache registration must also replace Umbraco's default local cache so transformed images remain in R2.

The `CloudflareR2FileSystemMiddlewareConditionalRequestTests` class verifies conditional and range delivery: every R2 object response is disposed after complete and partial delivery, malformed `If-Modified-Since` and `If-Unmodified-Since` dates are ignored instead of producing HTTP 500, valid dates are forwarded to R2 in UTC, a failed `If-Unmodified-Since` precondition returns HTTP 412, and `If-Range` serves the requested range only when its strong entity tag or date matches the current object, otherwise the complete object is returned with HTTP 200. It also verifies the object content type on single-range responses, a one-byte `bytes=0-0` range, the CRLF-delimited `multipart/byteranges` layout of multi-range responses, and the configured `Cache-Control` max-age with its seven-day default.

### Bucket Prefix Regression

The `CloudflareR2FileSystemBucketPrefixTests` class verifies the normalization of `MediaBucketPrefix` and `CacheBucketPrefix` (empty values, slashes, backslashes, lowercasing), that public URLs keep the Umbraco media path with a custom media prefix, that a sibling prefix is not treated as a duplicate, and that mirrored cache keys use the configured cache prefix.

### Storage Behavior Regression

The `CloudflareR2FileSystemStorageBehaviorTests` class verifies that seekable uploads reach R2 without an intermediate copy, non-seekable uploads are buffered completely, uploads from the configured threshold use the multipart API, opened objects are buffered in memory or in a self-deleting temporary file according to `MemoryBufferThresholdMegabytes`, the mirrored image copy is written only when `MirroredCacheEnabled` is `true`, media deletion lists cache entries only under the configured cache prefix, a `+` in a media path is preserved while percent-encoded characters are decoded, and a missing bucket name is reported against the options argument.

### Cache Retention Regression

The `CloudflareR2CacheRetentionHostedServiceTests` class verifies that only cache objects older than the cutoff are deleted across paged listings, deletions are split into batches of at most 1000 keys, nothing is listed without a bucket, only the `Single` and `SchedulingPublisher` server roles run the cleanup, the normal-mode, default and test-mode schedules, and the cleanup prefix derived from `CacheBucketPrefix`.

### Upload Validation Middleware

The `CloudflareR2UploadValidationExceptionMiddlewareTests` class verifies that an invalid image posted to the Management API `temporary-file` endpoint is rejected with an `application/problem+json` HTTP 400 response, a valid image reaches Umbraco, form posts to other endpoints are not pre-validated, and the request culture is applied to Management API requests only and restored afterwards.

### R2 Failure and Missing Media Regression

The `CloudflareR2FileSystemOperationTests` class verifies that asynchronous AWS failures are observed inside the synchronous filesystem exception boundary. Coverage includes metadata, object reads, list operations, existence checks, awaited deletes, `FileNotFoundException` translation for HTTP 404, and propagation of HTTP 403 authorization failures.

The `CloudflareR2FileSystemImageProviderTests` class verifies that the package composer runs after Umbraco's ImageSharp composer, the R2 provider remains ahead of the catch-all web-root provider, and the R2 cache/hash replace ImageSharp defaults. It also verifies that the provider performs one metadata request for the resolved R2 key, reuses successful metadata in the image resolver, propagates request cancellation, and does not hide HTTP 401 or 403 responses. Its pipeline regression invokes the real ImageSharp middleware and confirms that a missing R2 source reaches the next middleware as HTTP 404 instead of throwing HTTP 500.

### Configuration Sections

The `CloudflareR2ConnectionConfigurationTests` class verifies that the R2 account and API token are bound from the dedicated root `CloudflareR2` section and the media filesystem settings from `Umbraco:Storage:CloudflareR2:Media`, that credentials placed only in the filesystem section fail options validation, and that the package composer registers the keyed R2 client bound to the account in the root section without registering an unkeyed `IAmazonS3`. It also covers the `eu` jurisdiction, an `Endpoint` without `AccountId`, and the validation failures for an unsupported jurisdiction, an `http` endpoint, and a missing account with no endpoint.

### Smoke Endpoints

The `CloudflareR2SmokeTestsMiddlewareTests` class verifies the `GET /smoke/health` response, the HTTP 401 response to an anonymous `POST /smoke/media-upload` without any R2 request, the authentication of the request through the Umbraco backoffice scheme, the upload, read-back, and delete cycle of an authenticated `POST /smoke/media-upload`, the HTTP 500 response with cleanup of the temporary object when the read-back fails, and the forwarding of every other request to the next middleware.

### R2 Client and Request Compatibility

The `CloudflareR2ClientFactoryTests` class verifies the account-level endpoint (`https://<AccountId>.r2.cloudflarestorage.com`), the jurisdiction endpoints (`eu`, `fedramp`), the precedence of `Endpoint` over `AccountId` and `Jurisdiction`, the rejection of non-`https` endpoints, the `auto` signing region, path-style addressing, the on-demand checksum settings, and rejection of missing account or credential values. `CloudflareR2FileSystemOperationTests.AddFile_Stream_SendsR2CompatiblePutObjectRequest` verifies that uploads disable payload signing and default checksum validation and never send ACL, server-side encryption, or storage-class headers.

Unit tests use an in-memory client. Behavior against a real R2 bucket must be validated with the compatibility hosts or the smoke script.

## Package Build

Command:

```bash
dotnet build src/AF.Umbraco.Cloudflare.R2.Media.Storage/AF.Umbraco.Cloudflare.R2.Media.Storage.csproj
```

The package targets both `net9.0` and `net10.0`; the build must remain free of errors on both targets.

## Smoke endpoint

For explicitly enabled local or CI checks:

```bash
AF_SMOKE_TESTS=1
```

Available endpoints:

- `GET /smoke/health`: returns `{"status":"ok"}` once the host has started.
- `POST /smoke/media-upload`: requires an authenticated user and returns HTTP 401 to anonymous requests, without writing to R2. The request is authenticated by its current user or by the Umbraco backoffice sign-in cookie, because the smoke middleware runs before the Umbraco authentication middleware. An authenticated request writes a temporary object under the media prefix, reads it back, deletes it, and returns `{"status":"ok","content":"smoke-upload"}`. Any failure returns HTTP 500 and the temporary object is removed.

`scripts/run-host-smoke.sh <project_path> <tfm> <port> <bucket_name>` starts a host already built in `Release` on SQLite, with `AF_SMOKE_TESTS=1` and the R2 settings from `R2_ACCESS_KEY_ID`, `R2_SECRET_ACCESS_KEY`, `R2_ACCOUNT_ID` (required unless `R2_ENDPOINT` is set), and the optional `R2_JURISDICTION` and `R2_ENDPOINT` (mapped to the root `CloudflareR2` section), and `ASPNETCORE_ENVIRONMENT=Development`, because the endpoints are exposed only in that environment. It calls the health endpoint, checks that an anonymous upload request receives HTTP 401, signs in through the backoffice login endpoint (`POST /umbraco/management/api/v1/security/back-office/login`) as the `smoke-admin` user created by the unattended install, and calls the upload endpoint with the resulting cookie. The cookie jar is a temporary file removed on exit, and the credentials are passed to curl on standard input. The script waits up to `SMOKE_BOOT_TIMEOUT_SECONDS` seconds (default 180) for the host to answer the health endpoint. The script keeps an existing `appsettings.Local.json` aside as `appsettings.Local.json.smoke-backup` (git-ignored), writes a temporary one for the run, and restores the original on exit, or removes the temporary file when none existed. If a backup is left over from an interrupted run, the script stops until it is restored or removed.

The endpoints are disabled by default and must not be exposed in production without an explicit operational decision.

## Compatibility Hosts

The solution includes these hosts:

- `src/Umbraco.Cms.15.x`
- `src/Umbraco.Cms.16.x`
- `src/Umbraco.Cms.17.x`
- `src/Umbraco.Cms.18.x`

Use these hosts to validate Umbraco startup, media upload, `/media` reads, ImageSharp resize requests, R2 cache behavior, and localized messages. Use a dedicated development R2 bucket or dedicated key prefixes.

The workspace Run and Debug configuration includes Kestrel entries, with pre-launch build tasks (see [Development](DEVELOPMENT.md)), for every compatibility host from Umbraco 15.x through 18.x.

| Host | HTTP | HTTPS |
|---|---|---|
| Umbraco 15 | `http://localhost:5015` | `https://localhost:44375` |
| Umbraco 16 | `http://localhost:5016` | `https://localhost:44376` |
| Umbraco 17 | `http://localhost:5017` | `https://localhost:44377` |
| Umbraco 18 | `http://localhost:5018` | `https://localhost:44378` |

For Umbraco 18, set a local `Umbraco:CMS:Imaging:HMACSecretKey` in git-ignored `appsettings.Local.json` before exercising ImageSharp URLs. Release validation must cover an original URL with only `?v=...`, a transformed URL such as `?width=200&v=...`, a missing object, and confirmation that transformed output is written to the configured R2 cache.
