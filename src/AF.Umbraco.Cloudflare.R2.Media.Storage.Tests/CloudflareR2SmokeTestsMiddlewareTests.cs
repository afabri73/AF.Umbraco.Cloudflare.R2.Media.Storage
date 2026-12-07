using AF.Umbraco.Cloudflare.R2.Media.Storage.Middlewares;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Security.Claims;
using System.Text;
using Umbraco.Cms.Core;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies the opt-in smoke endpoints used by the host smoke script.
/// </summary>
public sealed class CloudflareR2SmokeTestsMiddlewareTests
{
    [Fact]
    public async Task Health_ReturnsOkWithoutCallingNext()
    {
        using var s3Client = new TestAmazonS3Client();
        var (middleware, _) = CreateMiddleware(s3Client);
        DefaultHttpContext context = CreateContext(HttpMethods.Get, "/smoke/health");
        bool nextCalled = false;

        await middleware.InvokeAsync(context, _ => { nextCalled = true; return Task.CompletedTask; });

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("{\"status\":\"ok\"}", ReadBody(context));
    }

    [Fact]
    public async Task MediaUpload_WritesReadsAndDeletesSmokeObject()
    {
        var store = new InMemoryObjects();
        using TestAmazonS3Client s3Client = store.CreateClient();
        var (middleware, _) = CreateMiddleware(s3Client);
        var authentication = new TestAuthenticationService(backOfficePrincipal: null);
        DefaultHttpContext context = CreateContext(HttpMethods.Post, "/smoke/media-upload", authentication, CreateAuthenticatedUser());

        await middleware.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("{\"status\":\"ok\",\"content\":\"smoke-upload\"}", ReadBody(context));
        PutObjectRequest put = Assert.Single(s3Client.PutRequests);
        Assert.StartsWith("media/smoke/", put.Key, StringComparison.Ordinal);
        Assert.Contains(put.Key, store.DeletedKeys);
        Assert.Empty(store.ExistingKeys);
        Assert.Empty(authentication.AuthenticatedSchemes);
    }

    [Fact]
    public async Task MediaUpload_AnonymousRequest_Returns401WithoutStorageCalls()
    {
        var store = new InMemoryObjects();
        using TestAmazonS3Client s3Client = store.CreateClient();
        var (middleware, _) = CreateMiddleware(s3Client);
        var authentication = new TestAuthenticationService(backOfficePrincipal: null);
        DefaultHttpContext context = CreateContext(HttpMethods.Post, "/smoke/media-upload", authentication);
        bool nextCalled = false;

        await middleware.InvokeAsync(context, _ => { nextCalled = true; return Task.CompletedTask; });

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal(string.Empty, ReadBody(context));
        Assert.Empty(s3Client.PutRequests);
        Assert.Empty(store.DeletedKeys);
        Assert.Equal([Constants.Security.BackOfficeAuthenticationType], authentication.AuthenticatedSchemes);
    }

    [Fact]
    public async Task MediaUpload_BackOfficeCookie_AuthenticatesAndRunsSmokeTest()
    {
        var store = new InMemoryObjects();
        using TestAmazonS3Client s3Client = store.CreateClient();
        var (middleware, _) = CreateMiddleware(s3Client);
        ClaimsPrincipal backOfficeUser = CreateAuthenticatedUser();
        var authentication = new TestAuthenticationService(backOfficeUser);
        DefaultHttpContext context = CreateContext(HttpMethods.Post, "/smoke/media-upload", authentication);

        await middleware.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("{\"status\":\"ok\",\"content\":\"smoke-upload\"}", ReadBody(context));
        Assert.Single(s3Client.PutRequests);
        Assert.Empty(store.ExistingKeys);
        Assert.Same(backOfficeUser, context.User);
        Assert.Equal([Constants.Security.BackOfficeAuthenticationType], authentication.AuthenticatedSchemes);
    }

    [Fact]
    public async Task MediaUpload_ReadFailure_Returns500AndDeletesSmokeObject()
    {
        var store = new InMemoryObjects { FailReads = true };
        using TestAmazonS3Client s3Client = store.CreateClient();
        var (middleware, _) = CreateMiddleware(s3Client);
        DefaultHttpContext context = CreateContext(
            HttpMethods.Post,
            "/smoke/media-upload",
            new TestAuthenticationService(backOfficePrincipal: null),
            CreateAuthenticatedUser());

        await middleware.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("Smoke test media upload failed.", ReadBody(context));
        PutObjectRequest put = Assert.Single(s3Client.PutRequests);
        Assert.Contains(put.Key, store.DeletedKeys);
        Assert.Empty(store.ExistingKeys);
    }

    [Fact]
    public async Task OtherRequests_AreForwardedToNextMiddleware()
    {
        using var s3Client = new TestAmazonS3Client();
        var (middleware, _) = CreateMiddleware(s3Client);
        DefaultHttpContext context = CreateContext(HttpMethods.Get, "/smoke/media-upload");
        bool nextCalled = false;

        await middleware.InvokeAsync(context, _ => { nextCalled = true; return Task.CompletedTask; });

        Assert.True(nextCalled);
        Assert.Empty(s3Client.PutRequests);
    }

    private static (CloudflareR2SmokeTestsMiddleware Middleware, StaticFileSystemProvider Provider) CreateMiddleware(IAmazonS3 s3Client)
    {
        var provider = new StaticFileSystemProvider(R2TestInfrastructure.CreateFileSystem(s3Client));
        return (new CloudflareR2SmokeTestsMiddleware(provider, NullLogger<CloudflareR2SmokeTestsMiddleware>.Instance), provider);
    }

    private static DefaultHttpContext CreateContext(
        string method,
        string path,
        IAuthenticationService? authentication = null,
        ClaimsPrincipal? user = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();

        if (authentication is not null)
        {
            context.RequestServices = new ServiceCollection()
                .AddSingleton(authentication)
                .BuildServiceProvider();
        }

        if (user is not null)
        {
            context.User = user;
        }

        return context;
    }

    private static ClaimsPrincipal CreateAuthenticatedUser() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "smoke-admin")], authenticationType: "Test"));

    private static string ReadBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Records the schemes requested by the middleware and authenticates the backoffice scheme with the configured principal.
    /// </summary>
    private sealed class TestAuthenticationService(ClaimsPrincipal? backOfficePrincipal) : IAuthenticationService
    {
        internal List<string?> AuthenticatedSchemes { get; } = [];

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            AuthenticatedSchemes.Add(scheme);

            return Task.FromResult(backOfficePrincipal is not null && scheme == Constants.Security.BackOfficeAuthenticationType
                ? AuthenticateResult.Success(new AuthenticationTicket(backOfficePrincipal, scheme))
                : AuthenticateResult.NoResult());
        }

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            throw new NotSupportedException();

        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            throw new NotSupportedException();

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) =>
            throw new NotSupportedException();

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Tracks object existence across the handlers of <see cref="TestAmazonS3Client"/>.
    /// </summary>
    private sealed class InMemoryObjects
    {
        private TestAmazonS3Client? _client;

        internal bool FailReads { get; init; }

        internal HashSet<string> DeletedKeys { get; } = [];

        internal IEnumerable<string> ExistingKeys =>
            (_client?.PutRequests.Select(request => request.Key) ?? []).Except(DeletedKeys);

        internal TestAmazonS3Client CreateClient()
        {
            _client = new TestAmazonS3Client
            {
                MetadataHandler = (request, _) => ExistingKeys.Contains(request.Key)
                    ? Task.FromResult(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK })
                    : Task.FromException<GetObjectMetadataResponse>(new AmazonS3Exception("Not found") { StatusCode = HttpStatusCode.NotFound }),
                ObjectHandler = (request, _) => FailReads
                    ? Task.FromException<GetObjectResponse>(new AmazonS3Exception("Read failed") { StatusCode = HttpStatusCode.InternalServerError })
                    : Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream("smoke-upload"u8.ToArray()) }),
                DeleteHandler = (request, _) =>
                {
                    DeletedKeys.Add(request.Key);
                    return Task.FromResult(new DeleteObjectResponse());
                }
            };

            return _client;
        }
    }
}
