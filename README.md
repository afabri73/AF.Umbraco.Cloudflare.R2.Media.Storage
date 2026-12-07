# AF.Umbraco.Cloudflare.R2.Media.Storage

Cloudflare R2 media storage provider for Umbraco 15/16/17/18 on .NET 9/10.

This package replaces the default media file system with a Cloudflare R2-backed implementation and includes:

- R2-backed implementation of Umbraco `IFileSystem` for Media.
- Middleware that serves media from R2 through Umbraco's media path (`/media`).
- ImageSharp integration for dynamic thumbnails.
- R2 cache for ImageSharp transformed images, plus an optional mirrored copy of uploaded images.
- Localized server-side validation for malformed image uploads.
- Startup validation of the settings, and an R2 connectivity check (enabled by default) that blocks app boot on connection failure.
- Optional package-hosted smoke endpoints (opt-in via `AF_SMOKE_TESTS=1`, Development environment only).
- Cache-retention cleanup in a background service, with normal and test modes.
- Streaming uploads with multipart upload for large files.
- Cache folder structure that mirrors the media folder structure.

The package talks to R2 through its S3-compatible API using the AWS SDK for .NET (`AWSSDK.S3`), pointed at the account endpoint `https://<AccountId>.r2.cloudflarestorage.com` with path-style addressing and the `auto` signing region.

## Compatibility

- Current package version: `1.0.0`
- Umbraco CMS: `15.x`, `16.x`, `17.x`, `18.x`
- .NET: `9.0`, `10.0` (Umbraco 17.x and 18.x require `10.0`)
- AWS SDK for .NET: `AWSSDK.S3` (used against the R2 S3-compatible endpoint)

## Differences from Amazon S3

R2 implements a subset of the Amazon S3 API. The following S3-specific features are not available in this package:

- `CannedACL` (per-object ACLs): R2 does not support `x-amz-acl` or `x-amz-grant-*`. Access is controlled by R2 API tokens and bucket settings.
- `ServerSideEncryptionMethod` (SSE-S3/SSE-KMS): R2 encrypts all objects at rest automatically and does not accept `x-amz-server-side-encryption`.
- `Region`: R2 always uses the `auto` region, so no region setting is needed.
- `BucketHostName` (CDN/public bucket URLs): media is always served through Umbraco. Custom domains and `r2.dev` public URLs are not supported in this version.
- The `AWS` configuration section (AWS profiles, `ServiceURL`, `ForcePathStyle`, `AWS_*` environment variables): R2 credentials and the account ID are configured in the dedicated root `CloudflareR2` section.

## Test hosts and smoke checks

- Local compatibility hosts are included under `src/Umbraco.Cms.15.x`, `src/Umbraco.Cms.16.x`, `src/Umbraco.Cms.17.x`, and `src/Umbraco.Cms.18.x`.
- Each host supports local overrides through `appsettings.Local.json`.
- VS Code Run and Debug configurations and their build tasks are available for every compatibility host.

| Host | HTTP | HTTPS |
|---|---|---|
| Umbraco 15 | `http://localhost:5015` | `https://localhost:44375` |
| Umbraco 16 | `http://localhost:5016` | `https://localhost:44376` |
| Umbraco 17 | `http://localhost:5017` | `https://localhost:44377` |
| Umbraco 18 | `http://localhost:5018` | `https://localhost:44378` |

Umbraco 18 uses `Umbraco:CMS:Imaging:HMACSecretKey`. The tracked `appsettings.json` contains an empty placeholder; set the real value only in the git-ignored `appsettings.Local.json`.

## Build and test

Build the package:

```bash
dotnet build src/AF.Umbraco.Cloudflare.R2.Media.Storage/AF.Umbraco.Cloudflare.R2.Media.Storage.csproj
```

Run unit tests:

```bash
dotnet test src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests.csproj
```

Create the NuGet package:

```bash
dotnet pack src/AF.Umbraco.Cloudflare.R2.Media.Storage/AF.Umbraco.Cloudflare.R2.Media.Storage.csproj -c Release -p:GeneratePackageOnBuild=false -o output
```

The package project sets `GeneratePackageOnBuild`, so a Release `dotnet build` also writes the `.nupkg` under `bin/Release`. Disable it when running `dotnet pack`: with both targets enabled, packing from a clean tree fails with `NU5026` because the `net10.0` satellite assemblies are not yet on disk.

The suite includes regression coverage for R2 client configuration, R2-compatible upload requests, exception translation, awaited deletes, ImageSharp composer/provider ordering, missing-object 404 handling, metadata reuse, authorization failures, query routing, legacy constructors, complete media delivery, custom processors, SVG uploads, rejection of invalid PNG content, conditional and range requests, upload and read buffering, multipart uploads, mirrored cache, cache retention, configuration sections and jurisdictions, bucket prefixes, and smoke endpoint authentication. Coverage by test class is described in [docs/TESTING.md](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/TESTING.md).

## Installation

Install from NuGet:

```bash
dotnet add package AF.Umbraco.Cloudflare.R2.Media.Storage
```

## Basic setup

### 1) Create the R2 bucket and API token

1. In the Cloudflare dashboard, create an R2 bucket.
2. Create an R2 API token with **Object Read & Write** permission, scoped to that bucket.
3. Note the **Access Key ID**, the **Secret Access Key** and your Cloudflare **Account ID**.

### 2) No `Program.cs` changes required

The package wires services and middleware automatically via a composer.
You only need to configure `appsettings*.json`.

### 3) Configure `appsettings*.json`

Minimal setup:

```json
{
  "CloudflareR2": {
    "AccountId": "YOUR_CLOUDFLARE_ACCOUNT_ID",
    "AccessKeyId": "YOUR_R2_ACCESS_KEY_ID",
    "SecretAccessKey": "YOUR_R2_SECRET_ACCESS_KEY"
  },
  "Umbraco": {
    "Storage": {
      "CloudflareR2": {
        "Media": {
          "BucketName": "your-media-bucket"
        }
      }
    }
  }
}
```

Optional object key prefixes:

```json
{
  "Umbraco": {
    "Storage": {
      "CloudflareR2": {
        "Media": {
          "MediaBucketPrefix": "tenant-a/media",
          "CacheBucketPrefix": "tenant-a/cache"
        }
      }
    }
  }
}
```

`MediaBucketPrefix` controls the internal R2 object key prefix for original media files. `CacheBucketPrefix` controls mirrored media cache and ImageSharp transformed cache keys. Public media URLs always use Umbraco's configured media path, normally `/media`.

The following optional settings of `Umbraco:Storage:CloudflareR2:Media` tune delivery, uploads and caching:

| Setting | Default | Description |
|---|---|---|
| `CacheControlMaxAgeSeconds` | `604800` (7 days) | `Cache-Control` max-age sent with original media served by the package. Range 0-31536000. |
| `MultipartUploadThresholdMegabytes` | `64` | Upload size from which media is sent to R2 with a multipart upload. Range 5-5120. |
| `MemoryBufferThresholdMegabytes` | `16` | Size up to which opened media and non-seekable uploads are buffered in memory; larger content uses a temporary file deleted on close. Range 0-1024. |
| `MirroredCacheEnabled` | `false` | Copies every uploaded image under `CacheBucketPrefix`. The package never reads the copy; enable it only for external consumers of the bucket. |

### 4) Keep secrets out of the repository

For public/open-source repositories, keep placeholders in `appsettings.Development.json` and store real local values in `appsettings.Local.json` (git-ignored).

In hosted environments, prefer environment variables or a secret store over configuration files:

```bash
CloudflareR2__AccountId=...
CloudflareR2__AccessKeyId=...
CloudflareR2__SecretAccessKey=...
Umbraco__Storage__CloudflareR2__Media__BucketName=...
# Optional, for buckets created with a jurisdiction (for example EU):
CloudflareR2__Jurisdiction=eu
# or, alternatively, the full endpoint URL (takes precedence over AccountId and Jurisdiction):
CloudflareR2__Endpoint=https://<AccountId>.eu.r2.cloudflarestorage.com
```

## Cache retention

Thumbnail cache retention is configurable via:

```json
{
  "Umbraco": {
    "Storage": {
      "CloudflareR2": {
        "Media": {
          "CacheRetention": {
            "Enabled": true,
            "NumberOfDays": 90,
            "SweepIntervalHours": 12,
            "StartupDelaySeconds": 180,
            "TestModeEnable": false,
            "TestModeSweepSeconds": 30,
            "TestModeMaxAgeMinutes": 10
          }
        }
      }
    }
  }
}
```

The values above are the defaults: cleanup is enabled unless `Enabled` is set to `false`.

Rules:

- Cleanup runs in a background service, never inside a media request, and only on the Umbraco server whose role is `Single` or `SchedulingPublisher`, so a load-balanced setup cleans the shared bucket once.
- The first sweep starts `StartupDelaySeconds` after startup; the next ones follow every `SweepIntervalHours`.
- `TestModeEnable = true` overrides `Enabled`.
- In normal mode, cleanup removes cache objects older than `NumberOfDays`.
- In test mode, cleanup sweep/max-age are controlled in seconds/minutes.

As an alternative to the package cleanup, R2 object lifecycle rules can expire objects under the cache prefix.

## Setup validation

- The connection and filesystem settings, including the nested `CacheRetention` values, are validated when Umbraco starts: an invalid value blocks startup with an error that names the setting, for example `CacheRetention.NumberOfDays`.
- When Umbraco starts, the package lists at most one object in the configured bucket to verify R2 connectivity and credentials.
- If the check fails, startup is blocked and a critical log entry is written.
- The check can be turned off with `Umbraco:Storage:CloudflareR2:Media:StartupConnectivityCheckEnabled` set to `false` (default `true`), for example when R2 is not reachable during deployment. A warning is then logged at every startup, and connection problems appear only on the first media operation.

## Smoke endpoints (opt-in)

For local validation and CI checks you can enable built-in smoke endpoints by setting:

```bash
AF_SMOKE_TESTS=1
```

Endpoints:

- `GET /smoke/health`
- `POST /smoke/media-upload` (writes, reads back, and deletes a temporary media object; requires a signed-in backoffice user and returns HTTP 401 to anonymous requests without writing to R2)

These endpoints are disabled by default and, because the health endpoint is unauthenticated, they are exposed only when the hosting environment is `Development`. `scripts/run-host-smoke.sh` verifies that an anonymous upload request receives HTTP 401, signs in as the `smoke-admin` user created by the unattended install, and runs the upload with the resulting backoffice cookie. It backs up an existing `appsettings.Local.json`, writes a temporary one for the smoke run and restores the original on exit. It reads the R2 credentials from the `R2_ACCESS_KEY_ID` and `R2_SECRET_ACCESS_KEY` environment variables, plus `R2_ACCOUNT_ID` (required unless `R2_ENDPOINT` is set) and the optional `R2_JURISDICTION` and `R2_ENDPOINT`.

## Logging and alerts

- Package logs are emitted in English and include the `[AFUCR2MS]` prefix for easy filtering.
- Startup connectivity failures are logged as critical and block Umbraco startup.
- Upload/cache/delete storage failures are logged with the same prefix and returned to users with localized alert messages.

## R2 object layout

- Original media files: `media/...` by default, or `{MediaBucketPrefix}/...` when configured.
- Mirrored media cache (supported images only, when `MirroredCacheEnabled` is `true`): `cache/...` by default, or `{CacheBucketPrefix}/...` when configured.
- ImageSharp transformed cache: `cache/...` by default, or `{CacheBucketPrefix}/...` when configured.
- For ease of management, cached images replicate the corresponding `media` folder hierarchy under the `cache` prefix.

## Localization for validation errors

The package includes localized messages for these languages, as neutral cultures:

- English (default resource, used for every other language)
- Italian (`it`)
- French (`fr`)
- Spanish (`es`)
- German (`de`)
- Danish (`da`)

Every regional culture of a translated language uses its translation, for example `it-IT` and `it-CH` both use `it`. A message missing from a translation falls back to English.

## Project documentation

For full technical documentation:

- [Documentation index](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/README.md)
- [API reference](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/API_REFERENCE.md)
- [Architecture](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/ARCHITECTURE.md)
- [Configuration](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/CONFIGURATION.md)
- [Development](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/DEVELOPMENT.md)
- [Testing](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/TESTING.md)
- [Maintenance](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/MAINTENANCE.md)
- [Project structure](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/PROJECT_STRUCTURE.md)
- [Changelog](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/CHANGELOG.md)
- [Technical manual](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/manuals/technical-manual.md)
- [User manual](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/docs/manuals/user-manual.md)

## Security checks

This repository runs automated secret scanning in GitHub Actions via Gitleaks (`.github/workflows/secret-scan.yml`).

## Security advisory notice

This package does not introduce the known Umbraco advisory `GHSA-69cg-w8vm-h229`, but it can be installed on Umbraco versions that may still include it.  
For production usage, always install the latest patched Umbraco release in your major/minor line.

## Attribution request (non-binding)

If you fork or modify this project, please consider adding credits to:

- Project: `AF.Umbraco.Cloudflare.R2.Media.Storage`
- Author: `Adriano Fabri`
- Url: `https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage`

## License

This project is licensed under MIT. See [LICENSE](https://github.com/afabri73/AF.Umbraco.Cloudflare.R2.Media.Storage/blob/main/LICENSE).
