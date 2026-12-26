using Arxtic.Application.Sources;
using Arxtic.Infrastructure.Connectors.Google;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Connectors.Google;

/// <summary>
/// <c>Sources:Google:*</c> (CONTRACTS C36): off and valid by default, empty values as unset, the client's two halves
/// together, server-side URLs the outbound guard would allow, a browser-facing authorize URL, and the caps' ranges.
/// </summary>
public class GoogleOptionsTests
{
    [Fact]
    public void NothingSet_IsValid_AndNotConfigured_WithGooglesUrls()
    {
        var options = Bind(new());

        Validate(options).Should().BeEmpty();
        options.Configured.Should().BeFalse();
        (options.Api, options.SheetsApi, options.OAuth, options.Authorize).Should().Be((
            "https://www.googleapis.com", "https://sheets.googleapis.com", "https://oauth2.googleapis.com",
            "https://accounts.google.com/o/oauth2/v2/auth"));
        (options.SheetRows, options.SheetColumns).Should().Be((2000, 50));
    }

    [Fact]
    public void EmptyValues_AsComposePassesThem_AreUnset()
    {
        var options = Bind(new()
        {
            ["Sources:Google:ClientId"] = "", ["Sources:Google:ClientSecret"] = "", ["Sources:Google:ApiBaseUrl"] = "",
            ["Sources:Google:SheetsApiBaseUrl"] = " ", ["Sources:Google:OAuthBaseUrl"] = "", ["Sources:Google:AuthorizeUrl"] = ""
        });

        Validate(options).Should().BeEmpty();
        options.Configured.Should().BeFalse();
        options.Api.Should().Be("https://www.googleapis.com");
    }

    [Fact]
    public void TheE2eStacksSettings_AreValid_WithTheStubAllowed()
    {
        var options = Bind(new()
        {
            ["Sources:Google:ClientId"] = "stub-google-client", ["Sources:Google:ClientSecret"] = "stub-google-secret",
            ["Sources:Google:ApiBaseUrl"] = "http://connector-stub:8080/google/api",
            ["Sources:Google:SheetsApiBaseUrl"] = "http://connector-stub:8080/google/api/sheets",
            ["Sources:Google:OAuthBaseUrl"] = "http://connector-stub:8080/google/oauth",
            ["Sources:Google:AuthorizeUrl"] = "http://localhost:17886/google/accounts/o/oauth2/v2/auth"
        });

        Validate(options, "connector-stub").Should().BeEmpty();
        options.Configured.Should().BeTrue();
        options.SheetsApi.Should().Be("http://connector-stub:8080/google/api/sheets");
        Validate(options).Should().HaveCount(3, "without the allowlist, http to the stub is refused for each server-side URL");
    }

    [Theory]
    [InlineData("Sources:Google:ClientId", "id", "Sources:Google:ClientId and Sources:Google:ClientSecret must be set together, or neither.")]
    [InlineData("Sources:Google:ClientSecret", "secret", "Sources:Google:ClientId and Sources:Google:ClientSecret must be set together, or neither.")]
    [InlineData("Sources:Google:ApiBaseUrl", "http://www.googleapis.com", "Sources:Google:ApiBaseUrl must use https.")]
    [InlineData("Sources:Google:SheetsApiBaseUrl", "not a url", "Sources:Google:SheetsApiBaseUrl must be an absolute https URL.")]
    [InlineData("Sources:Google:OAuthBaseUrl", "https://user:pass@oauth2.googleapis.com", "Sources:Google:OAuthBaseUrl can't have a user name or password.")]
    [InlineData("Sources:Google:AuthorizeUrl", "http://accounts.example.org/auth", "Sources:Google:AuthorizeUrl must use https.")]
    [InlineData("Sources:Google:MaxSheetRows", "0", "Sources:Google:MaxSheetRows must be between 1 and 20000.")]
    [InlineData("Sources:Google:MaxSheetColumns", "201", "Sources:Google:MaxSheetColumns must be between 1 and 200.")]
    public void AnInvalidValue_StopsStartup_SayingWhy(string key, string value, string error) =>
        Validate(Bind(new() { [key] = value })).Should().Equal(error);

    [Fact]
    public void AnInvalidAllowlist_IsLeftToItsOwnCheck()
    {
        var options = Bind(new() { ["Sources:Google:ApiBaseUrl"] = "http://connector-stub:8080/google/api" });

        Validate(options, "https://bad/entry").Should().Equal(
            "Sources:Google:ApiBaseUrl must use https.");
    }

    [Fact]
    public void Startup_RefusesAnInvalidValue()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Sources:Google:ClientId"] = "only-the-id" }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<SourcesOptions>>(Options.Create(new SourcesOptions()));
        services.AddGoogleDriveConnector(configuration);
        using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IOptions<GoogleOptions>>().Value;

        act.Should().Throw<OptionsValidationException>().WithMessage("*must be set together*");
    }

    private static GoogleOptions Bind(Dictionary<string, string?> settings)
    {
        var options = new GoogleOptions();
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection(GoogleOptions.SectionName).Bind(options);
        return options;
    }

    private static IEnumerable<string> Validate(GoogleOptions options, params string[] allowedHosts)
    {
        var sources = TestOutbound.Allow(allowedHosts);
        var result = new GoogleOptionsValidator(sources).Validate(null, options);
        return result.Failed ? result.Failures! : [];
    }
}
