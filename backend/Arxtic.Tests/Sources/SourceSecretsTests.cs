using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>Secrets in a source's settings are stored encrypted for that source (C33.2).</summary>
public sealed class SourceSecretsTests
{
    private const string Settings = """{"owner":"acme","repo":"widgets","token":"ghp_secret"}""";

    private static Source GitHub(string settings = Settings) => new(Guid.NewGuid(), ConnectorType.GitHub, "Widgets", settings);

    [Fact]
    public void OnlyTheSecrets_AreEncrypted_AndTheyOpenAgain()
    {
        var source = GitHub().Sealed();

        source.ConnectionConfig.Should().Contain("\"owner\":\"acme\"").And.NotContain("ghp_secret");
        TestCredentials.App().OpenSettingsToRead(source).Should().Be(Settings);
        ConnectionConfigRedactor.Redact(source.ConnectionConfig).Should().Be(("""{"owner":"acme","repo":"widgets"}""", true));
    }

    [Fact]
    public void ASecret_OpensOnlyForItsOwnSource_AndWithTheAppsSecret()
    {
        var source = GitHub().Sealed();
        var other = GitHub(source.ConnectionConfig!);

        TestCredentials.App().Invoking(app => app.OpenSettingsToRead(other)).Should().Throw<SourceReadException>().WithMessage("The saved token can't be read any more.*");
        TestCredentials.App(TestCredentials.OtherSecret).Invoking(app => app.OpenSettingsToRead(source)).Should().Throw<SourceReadException>();
        TestCredentials.App(TestCredentials.OtherSecret, TestCredentials.Secret).OpenSettingsToRead(source).Should().Be(Settings, "the app's secret was changed");
        TestCredentials.App().OpenSettings(other).Should().Be("""{"owner":"acme","repo":"widgets"}""", "the rest can still be changed");
    }

    [Fact]
    public void ASecretThatWasStoredAsItIs_IsNotUsed() =>
        TestCredentials.App().Invoking(app => app.OpenSettingsToRead(GitHub())).Should().Throw<SourceReadException>()
            .Which.Message.Should().NotContain("ghp_secret");

    [Theory]
    [InlineData(ConnectorType.StaticDoc, """{"fileName":"a.txt","parsedContent":"token","token":"plain"}""")]
    [InlineData(ConnectorType.Manual, """{"text":"notes","token":"plain"}""")]
    public void WhatPeopleUploadOrType_IsContent(ConnectorType type, string settings)
    {
        var source = new Source(Guid.NewGuid(), type, "Notes", settings).Sealed();

        source.ConnectionConfig.Should().Be(settings);
        TestCredentials.App().OpenSettings(source).Should().Be(settings);
    }
}
