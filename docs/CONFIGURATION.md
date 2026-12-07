# Configuration Reference

## Required settings

Configure the R2 provider settings used by the package in your Umbraco host configuration. No `Program.cs` changes are required.

Settings are split into two sections.

The connection to R2 (account and API token) lives in the dedicated root `CloudflareR2` section:

| Setting | Required | Description |
|---|---|---|
| `AccountId` | Yes, unless `Endpoint` is set | Cloudflare account ID. The package builds the endpoint `https://<AccountId>.r2.cloudflarestorage.com`. |
| `AccessKeyId` | Yes | Access key ID of the R2 API token. |
| `SecretAccessKey` | Yes | Secret access key of the R2 API token. |
| `Jurisdiction` | No | Bucket jurisdiction: empty or `default` for the global endpoint, `eu` or `fedramp` for `https://<AccountId>.<jurisdiction>.r2.cloudflarestorage.com`. Case-insensitive; other values fail validation. |
| `Endpoint` | No | Full endpoint URL, for example `https://<AccountId>.eu.r2.cloudflarestorage.com`. Must be an absolute `https` URL. When set, it takes precedence over `AccountId` and `Jurisdiction`. |

Buckets created with a jurisdiction (for example EU) are reachable only through the matching endpoint: with the global endpoint R2 answers `403 AccessDenied`. Set either `Jurisdiction` or `Endpoint` for those buckets.

The media filesystem settings live in the `Umbraco:Storage:CloudflareR2:Media` section:

| Setting | Required | Description |
|---|---|---|
| `BucketName` | Yes | R2 bucket that stores media and cache objects. |
| `MediaBucketPrefix` | No | Object key prefix for original media. Default `media`. |
| `CacheBucketPrefix` | No | Object key prefix for mirrored and ImageSharp cache. Default `cache`. |
| `CacheRetention` | No | Cache cleanup settings: `Enabled` (default `true`), `NumberOfDays` (90), `SweepIntervalHours` (12), `StartupDelaySeconds` (180) and the test-mode values; see the [main README](../README.md#cache-retention). |
| `CacheControlMaxAgeSeconds` | No | `Cache-Control` max-age of delivered media. Default `604800` (7 days); range 0-31536000. |
| `MultipartUploadThresholdMegabytes` | No | Upload size from which the R2 multipart upload API is used. Default `64`; range 5-5120. |
| `MemoryBufferThresholdMegabytes` | No | Size up to which opened media and non-seekable uploads are buffered in memory; larger content uses a temporary file deleted on close. Default `16`; range 0-1024. |
| `MirroredCacheEnabled` | No | Copies every uploaded image under `CacheBucketPrefix`. Default `false`: the package never reads the copy. |
| `StartupConnectivityCheckEnabled` | No | Lists one object of the bucket at startup and blocks startup when R2 cannot be reached. Default `true`; when `false`, a warning is logged at startup instead. |

Both sections are validated at startup (`ValidateOnStart`), including the nested `CacheRetention` values: an out-of-range value, such as `CacheRetention:SweepIntervalHours` greater than `8760`, blocks startup with an error that names the setting.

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

The R2 client is created by `CloudflareR2ClientFactory` with these fixed settings: path-style addressing, signing region `auto`, and request/response checksums computed only when an operation requires them. Uploads disable payload signing and default checksum validation, as recommended by Cloudflare for the AWS SDK for .NET.

The client is registered as a keyed service (`CloudflareR2ClientFactory.ServiceKey`), so it never replaces an `IAmazonS3` registered by the host application for other purposes.

### Settings not available on R2

The following S3 settings are not available because R2 does not support them or they are not needed:

- `CannedACL`: R2 does not support per-object ACLs.
- `ServerSideEncryptionMethod`: R2 encrypts every object at rest automatically.
- `Region`: R2 always uses the `auto` region.
- `BucketHostName`: media is always served through Umbraco.
- The `AWS` section and `AWS_*` environment variables: credentials are configured in the root `CloudflareR2` section.

### Optional R2 object prefixes

`Umbraco:Storage:CloudflareR2:Media:MediaBucketPrefix` controls the internal R2 object key prefix used for original media files. It defaults to `media`.

`Umbraco:Storage:CloudflareR2:Media:CacheBucketPrefix` controls the internal R2 object key prefix used for mirrored media cache and ImageSharp transformed cache files. It defaults to `cache`.

Both values are normalized by trimming leading/trailing slashes, converting backslashes to forward slashes, removing empty path segments, and lowercasing the prefix. Empty values fall back to their defaults.

These settings do not change the public Umbraco media URL path. Public URLs continue to use `Umbraco:CMS:Global:UmbracoMediaPath` (normally `/media`) in every case.

## Operational recommendations

- Use an R2 API token with **Object Read & Write** permission scoped only to the target bucket.
- Keep production credentials out of source control: use environment variables (for example `CloudflareR2__SecretAccessKey`) or a secret store.
- Validate read/write/list/delete permissions for media and cache keys.
- Keep local credentials only in git-ignored `appsettings.Local.json`.

### Umbraco 18 ImageSharp HMAC secret

Umbraco 18 uses `Umbraco:CMS:Imaging:HMACSecretKey` to protect ImageSharp URLs. In the repository compatibility host, the tracked `appsettings.json` contains an empty placeholder and `appsettings.Development.json` does not override it. Configure the real secret only in git-ignored `appsettings.Local.json`:

```json
{
  "Umbraco": {
    "CMS": {
      "Imaging": {
        "HMACSecretKey": "YOUR_LOCAL_SECRET"
      }
    }
  }
}
```

Use a unique, high-entropy value for each environment and never commit it.

## Smoke endpoints (opt-in)

Enable smoke endpoints for local validation and CI by setting:

```bash
AF_SMOKE_TESTS=1
```

Endpoints:

- `GET /smoke/health`
- `POST /smoke/media-upload` (requires a signed-in backoffice user; anonymous requests receive HTTP 401)

These endpoints are disabled by default and are exposed only when the hosting environment is `Development`, because the health endpoint is unauthenticated.
