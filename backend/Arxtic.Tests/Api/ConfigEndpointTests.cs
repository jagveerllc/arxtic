using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Tests.Connectors;
using Arxtic.Tests.TestSupport;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>Arxtic's part of <c>GET /api/config</c>, which the web app starts from. It never has a secret.</summary>
public sealed class ConfigEndpointTests
{
    [Fact]
    public async Task EverythingOptionalIsOffByDefault()
    {
        var config = await ReadAsync([]);

        var settings = config.GetProperty("settings");
        Assert.Equal(["ai", "assistant", "answers", "hooks", "connectors"], settings.EnumerateObject().Select(p => p.Name));
        Assert.Empty(settings.GetProperty("ai").GetProperty("models").EnumerateArray());
        foreach (var name in new[] { "assistant", "answers", "hooks" })
            Assert.False(settings.GetProperty(name).GetBoolean(), name);
        var connectors = settings.GetProperty("connectors");
        Assert.Equal(["StaticDoc", "GitHub", "Api", "Rss", "Manual", "WebPage", "Notion", "Slack", "Jira", "Linear", "Confluence"],
            connectors.GetProperty("available").EnumerateArray().Select(t => t.GetString()));
        Assert.False(connectors.GetProperty("githubApp").GetBoolean());
        var features = config.GetProperty("customization").GetProperty("features");
        foreach (var name in new[] { "apiKeys", "mcp", "connectors", "publicPages" })
            Assert.True(features.GetProperty(name).GetBoolean(), name);
    }

    [Fact]
    public async Task WhatIsSetUp_IsReportedWithoutItsSecrets()
    {
        var app = GitHubAppTests.App().App;
        var config = await ReadAsync(new()
        {
            ["Ai:Provider"] = "anthropic",
            ["Ai:ApiKey"] = "ai-secret-key",
            ["Ai:Model"] = "claude-sonnet-5-5",
            ["Retrieval:Enabled"] = "true",
            ["Retrieval:Provider"] = "openai",
            ["Retrieval:BaseUrl"] = "http://embed.internal:8000/v1",
            ["Retrieval:Model"] = "embed-model",
            ["Retrieval:ApiKey"] = "embedding-secret-key",
            ["GitHub:App:AppId"] = app.AppId,
            ["GitHub:App:Slug"] = app.Slug,
            ["GitHub:App:ClientId"] = app.ClientId,
            ["GitHub:App:ClientSecret"] = app.ClientSecret,
            ["GitHub:App:PrivateKey"] = app.PrivateKey,
            ["GitHub:App:WebhookSecret"] = app.WebhookSecret,
            ["Sources:Hooks:Enabled"] = "true",
            ["Database:Password"] = "db-password"
        });

        var settings = config.GetProperty("settings");
        Assert.Equal("claude-sonnet-5-5", Assert.Single(settings.GetProperty("ai").GetProperty("models").EnumerateArray()).GetProperty("id").GetString());
        foreach (var name in new[] { "assistant", "answers", "hooks" })
            Assert.True(settings.GetProperty(name).GetBoolean(), name);
        Assert.True(settings.GetProperty("connectors").GetProperty("githubApp").GetBoolean());
        foreach (var secret in new[] { "ai-secret-key", "embedding-secret-key", "embed.internal", app.ClientSecret, app.WebhookSecret,
                     "PRIVATE KEY", "db-password", TestSecret, FakeAccounts.Settings["Accounts:ApiUrl"]! })
            Assert.DoesNotContain(secret, config.GetRawText());
    }

    private static string TestSecret => FakeAccounts.Settings["App:SigningSecret"]!;

    private static async Task<JsonElement> ReadAsync(Dictionary<string, string?> settings)
    {
        await using var factory = new ArxticApiFactory(settings);
        return await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/config");
    }
}
