using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp.Web.DependencyInjection;
using System;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Infrastructure.DependencyInjection;
using Umbraco.Cms.Web.Common.ApplicationBuilder;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Extensions
{
    /// <summary>
    /// Provides extension methods to register the package as Umbraco media filesystem.
    /// </summary>
    public static class CloudflareR2MediaFileSystemExtensions
    {
        /// <summary>
        /// Registers an <see cref="ICloudflareR2FileSystem" /> and its dependencies configured for media.
        /// </summary>
        /// <param name="builder">The <see cref="IUmbracoBuilder" />.</param>
        /// <returns>
        /// The <see cref="IUmbracoBuilder" />.
        /// </returns>
        /// <exception cref="System.ArgumentNullException"><paramref name="builder"/> is null.</exception>
        public static IUmbracoBuilder AddCloudflareR2MediaFileSystem(this IUmbracoBuilder builder)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));

            builder.AddCloudflareR2FileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName, "~/media",
                (options, provider) =>
                {
                    var globalSettingsOptions = provider.GetRequiredService<IOptions<GlobalSettings>>();
                    options.VirtualPath = globalSettingsOptions.Value.UmbracoMediaPath;
                });

            builder.Services.TryAddSingleton<CloudflareR2FileSystemMiddleware>();

            ConfigureImageSharp(builder.Services);

            builder.SetMediaFileSystem(provider => provider.GetRequiredService<ICloudflareR2FileSystemProvider>()
                .GetFileSystem(CloudflareR2FileSystemOptions.MediaFileSystemName));

            return builder;
        }

        /// <summary>
        /// Registers the R2 image provider as the first ImageSharp provider, together with the R2 image cache and the
        /// scoped cache hash.
        /// </summary>
        /// <param name="services">The service collection that receives the ImageSharp registrations.</param>
        internal static void ConfigureImageSharp(IServiceCollection services)
        {
            new CloudflareR2ImageSharpBuilder(services)
                .InsertProvider<CloudflareR2FileSystemImageProvider>(0)
                .SetCache<CloudflareR2FileSystemImageCache>()
                .SetCacheHash<CloudflareR2ScopedCacheHash>();
        }

        /// <summary>
        /// Minimal <see cref="IImageSharpBuilder"/> used to apply the ImageSharp registration extensions to a service collection.
        /// </summary>
        /// <param name="services">The service collection to configure.</param>
        private sealed class CloudflareR2ImageSharpBuilder(IServiceCollection services) : IImageSharpBuilder
        {
            public IServiceCollection Services { get; } = services;
        }

        /// <summary>
        /// Registers a <see cref="ICloudflareR2FileSystem" /> and its dependencies configured for media.
        /// </summary>
        /// <param name="builder">The <see cref="IUmbracoBuilder" />.</param>
        /// <param name="configure">An action used to configure the <see cref="CloudflareR2FileSystemOptions" />.</param>
        /// <returns>
        /// The <see cref="IUmbracoBuilder" />.
        /// </returns>
        /// <exception cref="System.ArgumentNullException"><paramref name="builder"/> or <paramref name="configure"/> is null.</exception>
        public static IUmbracoBuilder AddCloudflareR2MediaFileSystem(this IUmbracoBuilder builder, Action<CloudflareR2FileSystemOptions> configure)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            AddCloudflareR2MediaFileSystem(builder);

            builder.Services
                .AddOptions<CloudflareR2FileSystemOptions>(CloudflareR2FileSystemOptions.MediaFileSystemName)
                .Configure(configure);

            return builder;
        }

        /// <summary>
        /// Registers a <see cref="ICloudflareR2FileSystem" /> and its dependencies configured for media.
        /// </summary>
        /// <param name="builder">The <see cref="IUmbracoBuilder" />.</param>
        /// <param name="configure">An action used to configure the <see cref="CloudflareR2FileSystemOptions" />.</param>
        /// <returns>
        /// The <see cref="IUmbracoBuilder" />.
        /// </returns>
        /// <exception cref="System.ArgumentNullException"><paramref name="builder"/> or <paramref name="configure"/> is null.</exception>
        public static IUmbracoBuilder AddCloudflareR2MediaFileSystem(this IUmbracoBuilder builder, Action<CloudflareR2FileSystemOptions, IServiceProvider> configure)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            AddCloudflareR2MediaFileSystem(builder);

            builder.Services
                .AddOptions<CloudflareR2FileSystemOptions>(CloudflareR2FileSystemOptions.MediaFileSystemName)
                .Configure(configure);

            return builder;
        }

        /// <summary>
        /// Adds the <see cref="CloudflareR2FileSystemMiddleware" />.
        /// </summary>
        /// <param name="builder">The <see cref="IUmbracoApplicationBuilderContext" />.</param>
        /// <returns>
        /// The <see cref="IUmbracoApplicationBuilderContext" />.
        /// </returns>
        /// <exception cref="System.ArgumentNullException"><paramref name="builder"/> is null.</exception>
        public static IUmbracoApplicationBuilderContext UseCloudflareR2MediaFileSystem(this IUmbracoApplicationBuilderContext builder)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));

            UseCloudflareR2MediaFileSystem(builder.AppBuilder);

            return builder;
        }

        /// <summary>
        /// Adds the <see cref="CloudflareR2FileSystemMiddleware" />.
        /// </summary>
        /// <param name="app">The <see cref="IApplicationBuilder" />.</param>
        /// <returns>
        /// The <see cref="IApplicationBuilder" />.
        /// </returns>
        /// <exception cref="System.ArgumentNullException"><paramref name="app"/> is null.</exception>
        public static IApplicationBuilder UseCloudflareR2MediaFileSystem(this IApplicationBuilder app)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));

            app.UseMiddleware<CloudflareR2FileSystemMiddleware>();

            return app;
        }
    }
}
