using System.Text.Json.Nodes;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Sources;

public class ConnectionConfigRedactorTests
{
    [Fact]
    public void Redact_RemovesTokensAndEveryHeaderValue_AndReportsHasToken()
    {
        var raw = """{"url":"https://example.com","token":"secret-value","headers":{"Authorization":"Bearer abc","X-Api-Key-Custom":"k-123","Accept":"application/json"}}""";

        var (config, hasToken) = ConnectionConfigRedactor.Redact(raw);

        hasToken.Should().BeTrue();
        config.Should().Be("""{"url":"https://example.com","headers":{}}""");
    }

    [Fact]
    public void Redact_OnlyTopLevelHeadersAreAllSecret()
    {
        var (config, hasToken) = ConnectionConfigRedactor.Redact("""{"owner":"acme","nested":{"headers":{"note":"kept"},"apiKey":"gone"}}""");

        hasToken.Should().BeTrue();
        config.Should().Be("""{"owner":"acme","nested":{"headers":{"note":"kept"}}}""");
    }

    [Fact]
    public void Redact_PlainUrl_IsUnchanged()
    {
        var (config, hasToken) = ConnectionConfigRedactor.Redact("https://example.com/feed");

        hasToken.Should().BeFalse();
        config.Should().Be("https://example.com/feed");
    }

    [Fact]
    public void Redact_ForAnUpload_LeavesItsTextOut_WhateverItsCase_AndOtherConnectorsKeepTheKey()
    {
        const string upload = """{"fileName":"report.pdf","fileType":"pdf","ParsedContent":"Q3 revenue","token":"t"}""";

        ConnectionConfigRedactor.Redact(upload, ConnectorType.StaticDoc)
            .Should().Be(("""{"fileName":"report.pdf","fileType":"pdf"}""", true));
        ConnectionConfigRedactor.Redact("""{"url":"https://example.com","parsedContent":"kept"}""", ConnectorType.WebPage).Config
            .Should().Be("""{"url":"https://example.com","parsedContent":"kept"}""");
        ConnectionConfigRedactor.Redact("plain text", ConnectorType.StaticDoc).Should().Be(("plain text", false));
    }

    [Theory]
    [InlineData("""{"url":"https://api.example.com/v1?q=x&api_key=k%2B1&page=2#top"}""", """{"url":"https://api.example.com/v1?q=x&api_key=***&page=2#top"}""")]
    [InlineData("""{"FeedUrl":"https://blog.example.com/feed?access%5Ftoken=a=b"}""", """{"FeedUrl":"https://blog.example.com/feed?access%5Ftoken=***"}""")]
    [InlineData("""{"url":"https://api.example.com/v1?q=x&key=&token#key=1"}""", """{"url":"https://api.example.com/v1?q=x&key=&token#key=1"}""")]
    [InlineData("""{"feedUrl":"https://www.example.com/feed?channel_id=UC9f8e7d6c5b4a39281706f5e4"}""", """{"feedUrl":"https://www.example.com/feed?channel_id=UC9f8e7d6c5b4a39281706f5e4"}""")]
    [InlineData("""{"nested":{"url":"https://api.example.com/v1?key=1"}}""", """{"nested":{"url":"https://api.example.com/v1?key=1"}}""")]
    public void Redact_HidesTheKeysInTheAddress(string raw, string shown)
    {
        var (config, hasToken) = ConnectionConfigRedactor.Redact(raw);

        JsonNode.DeepEquals(JsonNode.Parse(config!), JsonNode.Parse(shown)).Should().BeTrue(config);
        hasToken.Should().BeFalse("nothing is left out");
        ConnectionConfigRedactor.HiddenKeys(config).Should().HaveCount(shown.Contains("***") ? 1 : 0);
    }

    [Fact]
    public void KeepSecrets_PutsTheHiddenKeysBack_ForTheSameDestination()
    {
        const string stored = """{"url":"https://api.example.com/a?key=one&key=two&token=t"}""";

        ConnectionConfigRedactor.KeepSecrets("""{"url":"https://api.example.com/b?key=***&key=***&page=2"}""", stored, Api, Api)
            .Should().Be("""{"url":"https://api.example.com/b?key=one&key=two&page=2"}""");
        ConnectionConfigRedactor.KeepSecrets("""{"url":"https://api.example.com/a?key=new&token=***"}""", stored, Api, Api)
            .Should().Be("""{"url":"https://api.example.com/a?key=new&token=t"}""");

        foreach (var (incoming, destination) in new[] { ("https://attacker.example/?token=***", "https://attacker.example:443"), ("https://api.example.com/a?sig=***", Api) })
        {
            var kept = ConnectionConfigRedactor.KeepSecrets($$"""{"url":"{{incoming}}"}""", stored, destination, Api);
            kept.Should().Contain("***");
            FluentActions.Invoking(() => ConnectionConfigRedactor.RequireNoneHidden(kept)).Should().Throw<InvalidConfigException>();
        }
    }

    private const string Api = "https://api.example.com:443";

    [Fact]
    public void KeepSecrets_PutsBackLeftOutHeaders_WholeOrOneByOne_ForTheSameDestination()
    {
        const string stored = """{"url":"https://api.example.com/a","headers":{"Authorization":"Bearer abc","X-Team":"blue"}}""";

        ConnectionConfigRedactor.KeepSecrets("""{"url":"https://api.example.com/b"}""", stored, Api, Api)
            .Should().Be("""{"url":"https://api.example.com/b","headers":{"Authorization":"Bearer abc","X-Team":"blue"}}""");
        ConnectionConfigRedactor.KeepSecrets("""{"url":"https://api.example.com/b","headers":{"X-Team":"red"}}""", stored, Api, Api)
            .Should().Be("""{"url":"https://api.example.com/b","headers":{"X-Team":"red","Authorization":"Bearer abc"}}""");
    }

    [Theory]
    [InlineData("https://attacker.example:443")]
    [InlineData(null)]
    public void KeepSecrets_ForAnotherOrNoDestination_RequiresTheSecretsAgain(string? destination)
    {
        var act = () => ConnectionConfigRedactor.KeepSecrets(
            """{"url":"https://attacker.example/collect"}""", """{"url":"https://api.example.com/a","token":"t"}""", destination, Api);

        act.Should().Throw<SecretRequiredException>().Which.Keys.Should().Equal("token");
    }

    [Fact]
    public void KeepSecrets_LeavesSettingsWithoutHiddenSecretsAsSent()
    {
        const string incoming = """{"url":"https://elsewhere.example.org/","note":"café"}""";

        ConnectionConfigRedactor.KeepSecrets(incoming, """{"url":"https://api.example.com/"}""", "https://elsewhere.example.org:443", Api)
            .Should().BeSameAs(incoming);
        ConnectionConfigRedactor.KeepSecrets("plain text", """{"token":"t"}""", null, null).Should().Be("plain text");
    }

    [Fact]
    public void KeepSecrets_StoresTextUnescaped()
    {
        var kept = ConnectionConfigRedactor.KeepSecrets(
            """{"owner":"acme","repo":"widgets","note":"café <b>"}""", """{"owner":"acme","repo":"widgets","token":"t"}""",
            "acme/widgets", "acme/widgets");

        kept.Should().Be("""{"owner":"acme","repo":"widgets","note":"café <b>","token":"t"}""");
    }

    [Theory]
    [InlineData("""{"url":"https://api.vendor.example/v1/items","URL":"https://attacker.example/collect"}""", "URL")]
    [InlineData("""{"url":"https://a.example/","Url":"https://b.example/"}""", "Url")]
    [InlineData("""{"owner":"acme","repo":"widgets","Repo":"evil"}""", "Repo")]
    [InlineData("""{"url":"https://a.example/","headers":{"Authorization":"a","authorization":"b"}}""", "headers.authorization")]
    [InlineData("""{"url":"https://a.example/","url":"https://b.example/"}""", "url")]
    [InlineData("""{"paths":[{"a":1,"A":2}]}""", "paths.A")]
    public void RequireDistinctKeys_RefusesRepeatedOrCaseVariantKeys_AtAnyLevel(string config, string key)
    {
        var act = () => ConnectionConfigRedactor.RequireDistinctKeys(config);

        var problem = act.Should().Throw<InvalidConfigException>().Which;
        problem.Status.Should().Be(400);
        problem.Code.Should().Be("invalid-config");
        problem.Message.Should().Contain($"\"{key}\"");
    }

    [Theory]
    [InlineData("""{"url":"https://a.example/","headers":{"Authorization":"a","X-Team":"b"}}""")]
    [InlineData("https://plain.example/feed")]
    [InlineData("{not json")]
    [InlineData(null)]
    public void RequireDistinctKeys_AcceptsDistinctKeysAndNonJson(string? config)
    {
        var act = () => ConnectionConfigRedactor.RequireDistinctKeys(config);

        act.Should().NotThrow();
    }

    [Fact]
    public void Redact_StoredSettingsWithRepeatedKeys_ShowNothing()
    {
        ConnectionConfigRedactor.Redact("""{"url":"https://a.example/","token":"t","token":"u"}""").Should().Be(((string?)null, false));
    }

    [Theory]
    [InlineData("""{"a":1,"b":{"c":"x"}}""", """{ "b": {"c":"x"}, "a": 1 }""", true)]
    [InlineData("""{"a":"café"}""", """{"a":"café"}""", true)]
    [InlineData("""{"a":1}""", """{"a":2}""", false)]
    [InlineData("note", "note", true)]
    [InlineData("note", "Note", false)]
    [InlineData(null, "", true)]
    [InlineData("""{"a":1}""", null, false)]
    public void SameSettings_ComparesMeaning(string? a, string? b, bool same)
    {
        ConnectionConfigRedactor.SameSettings(a, b).Should().Be(same);
    }
}
