# Technical Manual

## Purpose

This manual describes the operational activities required to configure, test, release, and maintain `AF.Umbraco.Cloudflare.R2.Media.Storage`.

## Requirements

- .NET 10 SDK (pinned by `global.json`) and the .NET 9 runtime, to build and test both package targets, `net9.0` and `net10.0`.
- Umbraco CMS `15.x`, `16.x`, `17.x`, or `18.x` (`17.x` and `18.x` require `net10.0`).
- A Cloudflare R2 bucket.
- An R2 API token (Access Key ID and Secret Access Key) with Object Read & Write permission on the bucket, and the Cloudflare account ID.

## Local Setup

1. Clone the repository.
2. Configure one host under `src/Umbraco.Cms.*.x`.
3. Store real local values only in `appsettings.Local.json`, which must stay out of version control.
4. Verify `AccountId`, `AccessKeyId` and `SecretAccessKey` in the root `CloudflareR2` section, and `BucketName` in `Umbraco:Storage:CloudflareR2:Media`.
5. Select the matching workspace Run and Debug entry; pre-launch build tasks are available for every compatibility host from Umbraco 15.x through 18.x.
6. For the Umbraco 18 host, set `Umbraco:CMS:Imaging:HMACSecretKey` only in git-ignored `appsettings.Local.json`; leave the tracked placeholder empty.

| Host | HTTP | HTTPS |
|---|---|---|
| Umbraco 15 | `http://localhost:5015` | `https://localhost:44375` |
| Umbraco 16 | `http://localhost:5016` | `https://localhost:44376` |
| Umbraco 17 | `http://localhost:5017` | `https://localhost:44377` |
| Umbraco 18 | `http://localhost:5018` | `https://localhost:44378` |

## Build

```bash
dotnet build src/AF.Umbraco.Cloudflare.R2.Media.Storage/AF.Umbraco.Cloudflare.R2.Media.Storage.csproj
```

## Test

```bash
dotnet test src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests.csproj
```

The unit tests run on .NET 9 and .NET 10. They include regressions for accepted SVG uploads, rejected invalid PNG content, R2 exception translation, awaited deletes, ImageSharp provider ordering, missing-media handling, metadata reuse, query routing, dependency-injection activation, legacy constructors, complete R2 responses, custom processors, conditional and range requests, upload and read buffering, multipart uploads, mirrored cache, cache retention, configuration sections and jurisdictions, bucket prefixes, and smoke endpoint authentication. Coverage by test class is described in [Testing](../TESTING.md).

## Smoke Test

Enable smoke endpoints only for development or CI:

```bash
AF_SMOKE_TESTS=1
```

The endpoints are exposed only when the hosting environment is `Development`. `scripts/run-host-smoke.sh` keeps an existing `appsettings.Local.json` aside as `appsettings.Local.json.smoke-backup` and restores it on exit; if a backup is left over from an interrupted run, the script stops until it is restored or removed.

Verify:

- `GET /smoke/health`;
- `POST /smoke/media-upload`, which returns HTTP 401 to anonymous requests and requires a signed-in backoffice user, such as the `smoke-admin` user that `scripts/run-host-smoke.sh` signs in;
- no package-level errors in logs filtered by the `[AFUCR2MS]` prefix.

## Release

1. Run build and tests.
2. Validate the affected Umbraco hosts with a real media upload, direct media delivery, an ImageSharp transformation, and R2 cache inspection.
3. Update version, release notes, and changelog.
4. Generate the NuGet package.
5. Inspect the package metadata, dependency ranges, icon, README, assemblies, XML documentation, and release notes.
6. Publish and tag only after the generated package has passed validation.

## Troubleshooting

- SVG upload rejected: verify the installed version includes the `ImageSharpValidationFileTypes` rule.
- Corrupted PNG/JPG files accepted: verify the write path goes through ImageSharp validation and unit tests are executed.
- R2 errors during startup: check account ID, credentials, bucket, and token permissions.
- Media uploaded but no cache object: by default cache objects are created only by ImageSharp requests, because the mirrored copy requires `MirroredCacheEnabled`; verify image format, MIME detection, ImageSharp request commands, and write permissions on the configured `CacheBucketPrefix` (default `cache`).
- Existing media loads but a transformed URL such as `?width=200` returns HTTP 404: verify that the installed package composes after Umbraco's ImageSharp setup and that `CloudflareR2FileSystemImageProvider` is the first registered `IImageProvider`.
- Existing media with `?v=...` is not delivered: verify that the installed package strips unregistered ImageSharp commands before deciding whether the R2 middleware should serve the original object.
- Missing media returns HTTP 500: verify that the installed package includes per-object ImageSharp source checks and synchronous R2 exception translation; the regression suite must pass `ImageSharpPipeline_MissingObject_InvokesNextMiddlewareWith404`.
- Startup fails with an R2 connectivity error: verify the account ID, the token credentials, the bucket name, and that the token is scoped to the bucket. Where R2 cannot be reached during startup by design, set `StartupConnectivityCheckEnabled` to `false`.
- Startup fails with an `OptionsValidationException`: the message names the invalid setting, for example `CacheRetention.NumberOfDays`; correct it in `Umbraco:Storage:CloudflareR2:Media`.
