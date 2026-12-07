# Project Structure
_Last updated: 2026-12-07_

This document describes the package structure for `AF.Umbraco.Cloudflare.R2.Media.Storage`.

## Rules

- Package source code lives under `src/AF.Umbraco.Cloudflare.R2.Media.Storage`.
- Unit tests live under `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests`.
- `src/Umbraco.Cms.15.x`, `src/Umbraco.Cms.16.x`, `src/Umbraco.Cms.17.x`, and `src/Umbraco.Cms.18.x` are test hosts used for compatibility validation.
- Folders are organized by technical responsibility.
- XML documentation is expected across the package codebase (classes, methods, and properties).

## Main folders

- `Composers/`: Umbraco composition and dependency registration.
- `Core/`: Core R2 filesystem and stream handling logic.
- `Exceptions/`: Custom package exceptions.
- `Extensions/`: Extension methods and glue code.
- `Interfaces/`: Interfaces for abstractions and testing.
- `Middlewares/`: HTTP middleware integration points.
- `Options/`: Configuration option models.
- `Providers/`: External provider integrations.
- `Resources/`: Localized `.resx` resources for user-facing alert messages.
- `Resolvers/`: Runtime resolution and strategy helpers.
- `Services/`: Application services and orchestration logic.

## Key files

- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Core/CloudflareR2ClientFactory.cs`: AWS SDK client configuration for the R2 S3-compatible endpoint and the keyed service registration key.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Core/CloudflareR2FileSystem.cs`: main R2 filesystem implementation and cache flow.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Core/CloudflareR2Localization.cs`: shared request-culture resolution and localized messages.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Core/CloudflareR2ScopedCacheHash.cs`: ImageSharp cache keys grouped by source media path.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Core/ImageSharpValidationFileTypes.cs`: shared allow-list for formats that can be safely validated by ImageSharp.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Middlewares/CloudflareR2FileSystemMiddleware.cs`: direct R2 media delivery and ImageSharp command routing.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Services/CloudflareR2CacheRetentionHostedService.cs`: background cleanup of expired cache objects on the scheduling server.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Providers/CloudflareR2FileSystemImageProvider.cs`: per-object ImageSharp source resolution and missing-object handling.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Resolvers/CloudflareR2MediaImageResolver.cs`: source stream resolution with provider-supplied metadata.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/ImageSharpValidationFileTypesTests.cs`: regression tests for SVG bypass and invalid PNG rejection.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2ClientFactoryTests.cs`: regression tests for the R2 endpoint, signing region, and checksum settings.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2FileSystemOperationTests.cs`: regression tests for exception translation, awaited operations, and R2-compatible upload requests.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2FileSystemImageProviderTests.cs`: regression tests for provider ordering, metadata reuse, and missing-media pipeline behavior.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2FileSystemMiddlewareImageSharpTests.cs`: regression tests for original/transformed media query routing and dependency-injection activation.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2FileSystemMiddlewareConditionalRequestTests.cs`: regression tests for conditional requests, RFC 9110 ranges and `416` responses, response disposal, subscription release, and `Cache-Control`.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2FileSystemStorageBehaviorTests.cs`: regression tests for upload and read buffering, multipart uploads, mirrored cache, cache cleanup prefixes, and key decoding.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2CacheRetentionHostedServiceTests.cs`: regression tests for the background cache cleanup, page-by-page deletion, delete errors, and resilience to R2 timeouts.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2UploadValidationExceptionMiddlewareTests.cs`: regression tests for temporary-file upload validation and request culture scope.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2ConnectionConfigurationTests.cs`: regression tests for the configuration sections, jurisdictions, endpoint validation, and keyed client registration.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2SmokeTestsMiddlewareTests.cs`: regression tests for the smoke endpoints and the authentication of the upload endpoint.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2FileSystemBucketPrefixTests.cs`: regression tests for media and cache prefix normalization.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2LocalizationTests.cs`: regression tests for culture resolution, neutral-culture fallback, and safe message formatting.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2ScopedCacheHashTests.cs`: regression tests for cache keys with custom media paths, absolute URLs, and names with spaces.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/CloudflareR2OptionsLifecycleTests.cs`: regression tests for startup option validation, the optional connectivity check, subscription release, and logs without personal data.
- `src/AF.Umbraco.Cloudflare.R2.Media.Storage.Tests/R2TestInfrastructure.cs`: shared test doubles for R2, options, hosting, and logging.
- `src/Directory.Build.targets`: injects the package `ProjectReference` into the compatibility hosts at build time.
- `scripts/run-host-smoke.sh`: host smoke run against an R2 bucket, with backoffice sign-in for the upload check.
- `global.json`: pins the .NET 10 SDK used to build both package targets.
- `.editorconfig`: formatting and naming rules checked by `dotnet format`, and the string-comparison analyzers of the package.
- `.github/workflows/build-test-pack.yml`: format check, package build and test on .NET 9 and .NET 10 for pushes and pull requests to `main`, and manual NuGet artifact generation. Actions are pinned by commit SHA.

## Package and Marketplace assets

- `brand/Logo.jpg`: NuGet package icon, packed at the package root and referenced by `PackageIcon` in the package project.
- `README.md`: packed at the package root and referenced by `PackageReadmeFile`. Links to repository files use absolute GitHub URLs, because relative links do not resolve in the README shown on NuGet.
- `umbraco-marketplace.json`: Umbraco Marketplace listing metadata, read from the repository root. Its properties are described by the Marketplace schema referenced by its `$schema` property.
- `assets/Cloudflare-R2-*.png`: Cloudflare R2 dashboard screenshots used by the Marketplace listing through `raw.githubusercontent.com` URLs on the `main` branch.

## Localization resources

- Localized resource files for `CloudflareR2FileSystem` are centralized in `src/AF.Umbraco.Cloudflare.R2.Media.Storage/Resources`.
- Translations use neutral cultures (`it`, `fr`, `es`, `de`, `da`); the default resource is English. Resources are embedded with their default manifest names.

<!-- DOCSYNC:START -->
## Implementation Notes (Code-Aligned)

- User-facing alert messages are localized through `.resx` resources and must remain concise and non-technical.
- Technical logs remain in English and include diagnostic context for troubleshooting (while avoiding noisy temporary culture probes).
- Package logs use the `[AFUCR2MS]` prefix for quick filtering in Umbraco logs.
- XML documentation is expected on classes, interfaces, methods, properties, and relevant fields to support long-term maintainability.
- `/// <inheritdoc />` placeholders should be replaced with explicit summaries when maintainability documentation is required.
- Shared validation rules must remain covered by unit tests when they affect both middleware and filesystem paths.
<!-- DOCSYNC:END -->
