using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Extensions
{
    /// <summary>
    /// Provides extension methods to register named Cloudflare R2 filesystems in Umbraco.
    /// </summary>
    public static class CloudflareR2FileSystemExtensions
    {
        /// <summary>
        /// Registers a <see cref="ICloudflareR2FileSystem" /> in the <see cref="IServiceCollection" />, with its configuration
        /// loaded from <c>Umbraco:Storage:CloudflareR2:{name}</c> where {name} is the value of the <paramref name="name" /> parameter.
        /// The R2 account and API token are loaded from the root <c>CloudflareR2</c> section. Both option sets, including
        /// the nested cache retention settings, are validated when the application starts.
        /// </summary>
        /// <param name="builder">The <see cref="IUmbracoBuilder" />.</param>
        /// <param name="name">The name of the file system.</param>
        /// <param name="path">The path to map the filesystem to.</param>
        /// <returns>
        /// The <see cref="IUmbracoBuilder" />.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="name"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or whitespace.</exception>
        public static IUmbracoBuilder AddCloudflareR2FileSystem(this IUmbracoBuilder builder, string name, string path)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (name == null) throw new ArgumentNullException(nameof(name));
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Value cannot be null or whitespace.", nameof(path));

            builder.Services.TryAddSingleton<IMimeTypeResolver, MimeTypeResolver>();
            builder.Services.TryAddSingleton<ICloudflareR2FileSystemProvider, CloudflareR2FileSystemProvider>();

            builder.Services
                .AddOptions<CloudflareR2FileSystemOptions>(name)
                .BindConfiguration($"Umbraco:Storage:CloudflareR2:{name}")
                .Configure(options => options.VirtualPath = path)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // The R2 account and API token live in a dedicated root section, shared by every named filesystem.
            builder.Services
                .AddOptions<CloudflareR2ConnectionOptions>()
                .BindConfiguration(CloudflareR2ConnectionOptions.SectionName)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            return builder;
        }

        /// <summary>
        /// Registers a <see cref="ICloudflareR2FileSystem" /> in the <see cref="IServiceCollection" />, with its configuration
        /// loaded from <c>Umbraco:Storage:CloudflareR2:{name}</c> where {name} is the value of the <paramref name="name" /> parameter.
        /// The R2 account and API token are loaded from the root <c>CloudflareR2</c> section.
        /// </summary>
        /// <param name="builder">The <see cref="IUmbracoBuilder" />.</param>
        /// <param name="name">The name of the file system.</param>
        /// <param name="path">The path to map the filesystem to.</param>
        /// <param name="configure">An action used to configure the <see cref="CloudflareR2FileSystemOptions" />.</param>
        /// <returns>
        /// The <see cref="IUmbracoBuilder" />.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/>, <paramref name="name"/> or
        /// <paramref name="configure"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or whitespace.</exception>
        public static IUmbracoBuilder AddCloudflareR2FileSystem(this IUmbracoBuilder builder, string name, string path, Action<CloudflareR2FileSystemOptions> configure)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (name == null) throw new ArgumentNullException(nameof(name));
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Value cannot be null or whitespace.", nameof(path));
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            AddCloudflareR2FileSystem(builder, name, path);

            builder.Services
                .AddOptions<CloudflareR2FileSystemOptions>(name)
                .Configure(configure);

            return builder;
        }

        /// <summary>
        /// Registers a <see cref="ICloudflareR2FileSystem" /> in the <see cref="IServiceCollection" />, with its configuration
        /// loaded from <c>Umbraco:Storage:CloudflareR2:{name}</c> where {name} is the value of the <paramref name="name" /> parameter.
        /// The R2 account and API token are loaded from the root <c>CloudflareR2</c> section.
        /// </summary>
        /// <param name="builder">The <see cref="IUmbracoBuilder" />.</param>
        /// <param name="name">The name of the file system.</param>
        /// <param name="path">The path to map the filesystem to.</param>
        /// <param name="configure">An action used to configure the <see cref="CloudflareR2FileSystemOptions" />.</param>
        /// <returns>
        /// The <see cref="IUmbracoBuilder" />.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/>, <paramref name="name"/> or
        /// <paramref name="configure"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or whitespace.</exception>
        public static IUmbracoBuilder AddCloudflareR2FileSystem(this IUmbracoBuilder builder, string name, string path, Action<CloudflareR2FileSystemOptions, IServiceProvider> configure)
        {
            if (builder == null) throw new ArgumentNullException(nameof(builder));
            if (name == null) throw new ArgumentNullException(nameof(name));
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Value cannot be null or whitespace.", nameof(path));
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            AddCloudflareR2FileSystem(builder, name, path);

            builder.Services
                .AddOptions<CloudflareR2FileSystemOptions>(name)
                .Configure(configure);

            return builder;
        }
    }
}
