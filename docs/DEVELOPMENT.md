# Development Guide

## Scope

This guide documents the package project `src/AF.Umbraco.Cloudflare.R2.Media.Storage`.
Test hosts are available under:

- `src/Umbraco.Cms.15.x`
- `src/Umbraco.Cms.16.x`
- `src/Umbraco.Cms.17.x`
- `src/Umbraco.Cms.18.x`

## Local build

```bash
dotnet build src/AF.Umbraco.Cloudflare.R2.Media.Storage/AF.Umbraco.Cloudflare.R2.Media.Storage.csproj
```

## Unit tests

```bash
dotnet test src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests.csproj
```

The unit test project targets .NET 9 and .NET 10. It covers shared package rules that do not require a full Umbraco host, including upload validation, R2 exception translation, awaited deletes, ImageSharp provider ordering, missing-media behavior, metadata reuse, query routing, dependency-injection activation, legacy constructors, complete R2 responses, custom processors, conditional and range requests, upload and read buffering, multipart uploads, mirrored cache, cache retention, configuration sections and jurisdictions, bucket prefixes, and smoke endpoint authentication. Coverage by test class is described in [Testing](TESTING.md).

## Host validation quick checks

- Hosts do not require `Program.cs` changes; the package composer wires everything automatically.
- Run host smoke endpoints with `AF_SMOKE_TESTS=1` to validate boot and media upload path.
- Smoke endpoints:
  - `GET /smoke/health`
  - `POST /smoke/media-upload` (requires a signed-in backoffice user; anonymous requests receive HTTP 401)

| Host | Framework | HTTP | HTTPS |
|---|---|---|---|
| Umbraco 15 | .NET 9 / .NET 10 | `http://localhost:5015` | `https://localhost:44375` |
| Umbraco 16 | .NET 9 / .NET 10 | `http://localhost:5016` | `https://localhost:44376` |
| Umbraco 17 | .NET 10 | `http://localhost:5017` | `https://localhost:44377` |
| Umbraco 18 | .NET 10 | `http://localhost:5018` | `https://localhost:44378` |

Configure `AccountId`, `AccessKeyId` and `SecretAccessKey` in the root `CloudflareR2` section and `BucketName` in `Umbraco:Storage:CloudflareR2:Media` for a development R2 bucket only in `appsettings.Local.json`.

For Umbraco 18, also set `Umbraco:CMS:Imaging:HMACSecretKey` in git-ignored `appsettings.Local.json`. Keep the tracked placeholder empty.

## VS Code debugging (all hosts at once)

The Run & Debug view exposes a compound named **All hosts** that starts the four Kestrel
configurations (15.x-18.x) in one go, each with its own debug session, breakpoints, and Debug
Console. `stopAll` is enabled, so stopping one session stops them all.

Every configuration in the compound uses the single `build all hosts` task, which runs one
MSBuild invocation over `src/AF.Umbraco.Cloudflare.R2.Media.Storage.sln`. This is required: the hosts share
the package `ProjectReference`, and parallel per-project builds would compete over the same
`obj/` and `bin/` folders, producing non-deterministic failures such as
`Unable to use package assets cache due to I/O error`. VS Code does not start a second instance of
a task that is already running, so the compound builds once and then launches everything.

The workspace contains Kestrel configurations only, so the setup works on macOS, Linux and Windows. The .NET SDK
is taken from the `PATH`, without machine-specific paths.

MSBuild logs are written to the git-ignored `_artifacts/msbuild/` folder, one file per task, with
`verbosity=minimal` for the text log (a few KB). Full detail stays in the companion `.binlog`,
readable with MSBuild Structured Log Viewer.

`build all hosts` is also the default build task, so Cmd+Shift+B (Ctrl+Shift+B on Windows/Linux)
builds the whole solution.

When starting the compound, the Terminal panel must show a single build terminal: that confirms
task deduplication is working.

## Caching behavior

- When `MirroredCacheEnabled` is `true`, images are mirrored into cache using the original image stream; the option is disabled by default.
- Non-image files are not cached in this version.
- Image eligibility uses MIME detection first, then extension fallback.
- `bmp`, `tif`, and `tiff` are excluded from image cache.

## Debugging notes

- If an upload fails while writing the mirrored copy (only when `MirroredCacheEnabled` is `true`), verify R2 credentials and bucket permissions.
- An upload alone creates no cache object unless `MirroredCacheEnabled` is `true`; transformed cache entries are created on the first ImageSharp request (for example `?width=200`) and only for supported image formats.

## Localization behavior

- User-facing alert messages are localized via `.resx` resources.
- Resource files are stored under `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Resources`.
- Neutral/default fallback is `CloudflareR2FileSystem.resx` (English content).
- Translations use neutral cultures (`it`, `fr`, `es`, `de`, `da`), so every regional culture of a language uses the same file; any other language uses the default English resource.
- Resources use the default manifest names, `AF.Umbraco.Cloudflare.R2.Media.Storage.Resources.CloudflareR2FileSystem*`, read by `CloudflareR2Localization`.

## Documentation standards

- XML comments are required for classes, interfaces, methods, functions, and properties across the package codebase.
- XML comments and technical documentation for new or updated areas must be written in English.
- Prefer explicit XML comments over `<inheritdoc />` to keep implementation details self-contained for long-term maintenance.

<!-- DOCSYNC:START -->
## Implementation Notes (Code-Aligned)
- User-facing alert messages are localized through `.resx` resources and must remain concise and non-technical.
- Technical logs remain in English and include diagnostic context for troubleshooting (while avoiding noisy temporary culture probes).
- Package logs use the `[AFUCR2MS]` prefix for quick filtering in Umbraco logs.
- XML documentation is expected on classes, interfaces, methods, properties, and relevant fields to support long-term maintainability.
- `/// <inheritdoc />` placeholders should be replaced with explicit summaries when maintainability documentation is required.
- ImageSharp validation is limited to formats supported by the bundled decoders; SVG media must bypass that validation path.
<!-- DOCSYNC:END -->
