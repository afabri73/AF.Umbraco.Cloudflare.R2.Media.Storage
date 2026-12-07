using Amazon.S3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System;
using Umbraco.Cms.Imaging.ImageSharp;
using Umbraco.Cms.Web.Common.ApplicationBuilder;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Composers
{
    /// <summary>
    /// Composes package services and middleware required for Cloudflare R2 integration in Umbraco.
    /// </summary>
    [ComposeAfter(typeof(ImageSharpComposer))]
    public class CloudflareR2Composer : IComposer
    {
        /// <summary>
        /// Name of the environment variable that enables the smoke endpoints when its value is <c>1</c>.
        /// </summary>
        private const string SmokeTestsEnvironmentVariable = "AF_SMOKE_TESTS";

        /// <summary>
        /// Registers the R2 media filesystem, the keyed R2 client, the startup connectivity and cache retention hosted services,
        /// and the pipeline filters for media delivery, upload validation and, when enabled, the smoke endpoints.
        /// </summary>
        /// <param name="builder">The Umbraco builder.</param>
        public void Compose(IUmbracoBuilder builder)
        {
            bool smokeTestsEnabled = Environment.GetEnvironmentVariable(SmokeTestsEnvironmentVariable) == "1";

            builder.AddCloudflareR2MediaFileSystem();

            builder.Services.TryAddKeyedSingleton<IAmazonS3>(CloudflareR2ClientFactory.ServiceKey, (provider, _) =>
                CloudflareR2ClientFactory.CreateClient(provider
                    .GetRequiredService<IOptions<CloudflareR2ConnectionOptions>>()
                    .Value));
            builder.Services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
            builder.Services.TryAddTransient<CloudflareR2UploadValidationExceptionMiddleware>();

            if (smokeTestsEnabled)
            {
                builder.Services.TryAddTransient<CloudflareR2SmokeTestsMiddleware>();
            }
            builder.Services.AddHostedService<CloudflareR2StartupConnectivityHostedService>();
            builder.Services.AddHostedService<CloudflareR2CacheRetentionHostedService>();
            builder.Services.Configure<UmbracoPipelineOptions>(options =>
            {
                options.AddFilter(new UmbracoPipelineFilter("CloudflareR2MediaFileSystem")
                {
                    PrePipeline = app => app.UseCloudflareR2MediaFileSystem()
                });

                if (smokeTestsEnabled)
                {
                    options.AddFilter(new UmbracoPipelineFilter("CloudflareR2SmokeTests")
                    {
                        // The health endpoint is unauthenticated, so the smoke endpoints are exposed only in the Development environment.
                        PrePipeline = app =>
                        {
                            if (app.ApplicationServices.GetRequiredService<IWebHostEnvironment>().IsDevelopment())
                            {
                                app.UseMiddleware<CloudflareR2SmokeTestsMiddleware>();
                            }
                        }
                    });
                }

                options.AddFilter(new UmbracoPipelineFilter("CloudflareR2UploadValidation")
                {
                    PrePipeline = app => app.UseMiddleware<CloudflareR2UploadValidationExceptionMiddleware>()
                });
            });
        }
    }
}
