using AF.Umbraco.Cloudflare.R2.Media.Storage.Core;
using Microsoft.AspNetCore.Http;
using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Xunit;

namespace AF.Umbraco.Cloudflare.R2.Media.Storage.Tests;

/// <summary>
/// Verifies the shared culture resolution and the localized messages of the package.
/// </summary>
public sealed class CloudflareR2LocalizationTests
{
    /// <summary>
    /// Verifies that every specific culture of a translated language uses the neutral translation.
    /// </summary>
    /// <param name="cultureName">A specific culture of a translated language.</param>
    /// <param name="neutralName">The neutral culture of the translation.</param>
    [Theory]
    [InlineData("it-IT", "it")]
    [InlineData("it-CH", "it")]
    [InlineData("de-AT", "de")]
    [InlineData("fr-CA", "fr")]
    [InlineData("es-MX", "es")]
    [InlineData("da-DK", "da")]
    public void GetMessage_SpecificCulture_UsesNeutralTranslation(string cultureName, string neutralName)
    {
        string specific = CloudflareR2Localization.GetMessage(
            CloudflareR2Localization.UploadToR2FailedMessage, CultureInfo.GetCultureInfo(cultureName), "photo.png");
        string neutral = CloudflareR2Localization.GetMessage(
            CloudflareR2Localization.UploadToR2FailedMessage, CultureInfo.GetCultureInfo(neutralName), "photo.png");
        string english = CloudflareR2Localization.GetMessage(
            CloudflareR2Localization.UploadToR2FailedMessage, CultureInfo.InvariantCulture, "photo.png");

        Assert.Equal(neutral, specific);
        Assert.NotEqual(english, specific);
        Assert.Contains("photo.png", specific, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that a language without a translation uses the English resource.
    /// </summary>
    [Fact]
    public void GetMessage_UntranslatedCulture_UsesEnglish()
    {
        string japanese = CloudflareR2Localization.GetMessage(
            CloudflareR2Localization.InvalidImageFileMessage, CultureInfo.GetCultureInfo("ja-JP"), "a.png");
        string english = CloudflareR2Localization.GetMessage(
            CloudflareR2Localization.InvalidImageFileMessage, CultureInfo.InvariantCulture, "a.png");

        Assert.Equal(english, japanese);
        Assert.StartsWith("The selected file 'a.png'", english, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies that an unknown key is returned as the message instead of throwing.
    /// </summary>
    [Fact]
    public void GetMessage_UnknownKey_ReturnsKey() =>
        Assert.Equal("MissingKey", CloudflareR2Localization.GetMessage("MissingKey", CultureInfo.InvariantCulture));

    /// <summary>
    /// Verifies that a malformed template or missing arguments never throw.
    /// </summary>
    /// <param name="template">The template.</param>
    /// <param name="expected">The expected text.</param>
    [Theory]
    [InlineData("Broken {0", "Broken {0 a.png")]
    [InlineData("Two {0} {1}", "Two {0} {1} a.png")]
    [InlineData("Plain", "Plain")]
    [InlineData("File {0}", "File a.png")]
    public void Format_MalformedTemplate_DoesNotThrow(string template, string expected) =>
        Assert.Equal(expected, CloudflareR2Localization.Format(CultureInfo.InvariantCulture, template, "a.png"));

    /// <summary>
    /// Verifies that the <c>Accept-Language</c> header is read by quality, skipping invalid and excluded values.
    /// </summary>
    /// <param name="acceptLanguage">The header value.</param>
    /// <param name="expected">The expected culture name, or null.</param>
    [Theory]
    [InlineData("fr;q=0.2, de-DE;q=0.9", "de-DE")]
    [InlineData("not-a-culture-xyz, it-IT;q=0.5", "it-IT")]
    [InlineData("es;q=0", null)]
    [InlineData("", null)]
    public void ResolveRequestCulture_AcceptLanguage_HonorsQuality(string acceptLanguage, string? expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.AcceptLanguage = acceptLanguage;

        Assert.Equal(expected, CloudflareR2Localization.ResolveRequestCulture(context)?.Name);
    }

    /// <summary>
    /// Verifies that an explicit culture header takes precedence over <c>Accept-Language</c>, and an invalid one is skipped.
    /// </summary>
    [Fact]
    public void ResolveRequestCulture_ExplicitHeader_TakesPrecedence()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.AcceptLanguage = "de-DE";
        context.Request.Headers["X-UI-Culture"] = "not-a-culture-xyz";
        context.Request.Headers["X-Umbraco-Culture"] = "it-CH";

        Assert.Equal("it-CH", CloudflareR2Localization.ResolveRequestCulture(context)?.Name);
    }

    /// <summary>
    /// Verifies that no culture is resolved outside a request.
    /// </summary>
    [Fact]
    public void ResolveRequestCulture_NoContext_ReturnsNull() =>
        Assert.Null(CloudflareR2Localization.ResolveRequestCulture(null));

    /// <summary>
    /// Verifies that the invariant culture is not accepted as a request culture.
    /// </summary>
    [Fact]
    public void TryGetCulture_InvariantCulture_IsRejected()
    {
        Assert.False(CloudflareR2Localization.TryGetCulture(" ", out _));
        Assert.True(CloudflareR2Localization.TryGetCulture("it", out CultureInfo? culture));
        Assert.Equal("it", culture!.Name);
    }

    /// <summary>
    /// Verifies that every translation defines exactly the keys of the English resource, each with the same placeholders.
    /// </summary>
    /// <param name="cultureName">The neutral culture of a translation.</param>
    [Theory]
    [InlineData("it")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("es")]
    [InlineData("da")]
    public void Translation_MatchesEnglishKeysAndPlaceholders(string cultureName)
    {
        var resources = new ResourceManager(
            "AF.Umbraco.Cloudflare.R2.Media.Storage.Resources.CloudflareR2FileSystem",
            typeof(CloudflareR2Localization).Assembly);
        Dictionary<string, string> english = ReadResourceSet(resources, CultureInfo.InvariantCulture);
        Dictionary<string, string> translation = ReadResourceSet(resources, CultureInfo.GetCultureInfo(cultureName));

        Assert.NotEmpty(english);
        Assert.Equal(english.Keys.Order(StringComparer.Ordinal), translation.Keys.Order(StringComparer.Ordinal));

        foreach ((string key, string value) in english)
        {
            Assert.Equal(GetPlaceholders(value), GetPlaceholders(translation[key]));
            Assert.False(string.IsNullOrWhiteSpace(translation[key]), $"{cultureName}: {key} is empty.");
        }
    }

    private static Dictionary<string, string> ReadResourceSet(ResourceManager resources, CultureInfo culture)
    {
        ResourceSet set = resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException($"No resources for culture '{culture.Name}'.");

        return set.Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);
    }

    private static string[] GetPlaceholders(string value) =>
        [.. Regex.Matches(value, @"\{(\d+)[^}]*\}").Select(match => match.Value).Order(StringComparer.Ordinal)];
}
