using Arxtic.Application.Documents.Collab;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Collab;

/// <summary>
/// <c>Collab:*</c>: unset is fine (documents report the collab service unavailable); set but unusable stops startup.
/// </summary>
public class CollabOptionsValidatorTests
{
    private const string InternalSecret = "internal-secret-0123456789abcdef0123";
    private const string TokenSecret = "token-secret-0123456789abcdef0123456";

    [Fact]
    public void NothingSet_IsValid() => Validate(new CollabOptions()).Succeeded.Should().BeTrue();

    [Fact]
    public void EverythingSet_IsValid() =>
        Validate(new CollabOptions { Url = "http://collab:8080", InternalSecret = InternalSecret, TokenSecret = TokenSecret })
            .Succeeded.Should().BeTrue();

    [Theory]
    [InlineData("http://collab:8080", null, TokenSecret, "requires Collab:InternalSecret and Collab:TokenSecret")]
    [InlineData("http://collab:8080", InternalSecret, null, "requires Collab:InternalSecret and Collab:TokenSecret")]
    [InlineData("collab:8080", InternalSecret, TokenSecret, "absolute http or https URL")]
    [InlineData("ftp://collab", InternalSecret, TokenSecret, "absolute http or https URL")]
    [InlineData(null, "short", null, "Collab:InternalSecret must be at least 32 bytes")]
    [InlineData(null, null, "short", "Collab:TokenSecret must be at least 32 bytes")]
    [InlineData("http://collab:8080", InternalSecret, InternalSecret, "must be different")]
    public void UnusableSettings_FailValidation(string? url, string? internalSecret, string? tokenSecret, string error) =>
        Validate(new CollabOptions { Url = url, InternalSecret = internalSecret, TokenSecret = tokenSecret })
            .FailureMessage.Should().Contain(error);

    [Fact]
    public void TheApi_RefusesToStart_WithAUrlButNoSecrets()
    {
        using var factory = new ArxticApiFactory(new Dictionary<string, string?> { ["Collab:Url"] = "http://collab:8080" });

        var act = () => factory.CreateClient();

        act.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("Collab:Url requires");
    }

    [Fact]
    public void TheApi_Starts_WithoutAnyCollabSettings()
    {
        using var factory = new ArxticApiFactory();

        factory.CreateClient().Should().NotBeNull();
        factory.Services.GetRequiredService<IOptions<CollabOptions>>().Value.ServiceConfigured.Should().BeFalse();
    }

    private static ValidateOptionsResult Validate(CollabOptions options) => new CollabOptionsValidator().Validate(null, options);
}
