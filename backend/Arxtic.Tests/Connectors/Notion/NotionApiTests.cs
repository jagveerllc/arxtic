using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Workspaces;
using Arxtic.Infrastructure.Connectors;
using Arxtic.Infrastructure.Connectors.Notion;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Arxtic.Tests.Connectors.Notion;

/// <summary>
/// Notion through the API (CONTRACTS C31.4, C33.4, C37): its catalog entry, and a pasted token checked by the real
/// checker against the fake Notion, stored encrypted, and never shown or logged.
/// </summary>
public class NotionApiTests
{
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly FakeNotion _notion = new();
    private readonly FakeOutsideAccounts _accounts = new();
    private readonly CapturedLogs _logs = new();

    private ArxticApiFactory Factory(Dictionary<string, string?>? settings = null) =>
        new(
            new Dictionary<string, string?>(settings ?? []) { ["App:SigningSecret"] = TestCredentials.Secret },
            services =>
            {
                services.AddSingleton<IAccessControlService>(new OwnerAccess());
                services.AddFakeAccounts(_accounts);
                services.AnswerOutbound(() => _notion.Handler);
                services.RemoveAll<INotionPacer>();
                services.AddSingleton<INotionPacer>(_notion.Pacer);
                services.AddSingleton<ILoggerProvider>(_logs);
            });

    private string CredentialsPath => $"/api/workspaces/acme/projects/{_projectId}/credentials/notion";

    [Fact]
    public async Task TheCatalog_ListsNotion_WithTokens_AndOAuthOnceItsClientIsSet()
    {
        await using (var factory = Factory())
        {
            var notion = (await factory.SignedIn("user|olivia", "Olivia").GetFromJsonAsync<JsonElement>("/api/connectors")).EnumerateArray()
                .Single(d => d.GetProperty("type").GetString() == "Notion");
            (notion.GetProperty("credentialProvider").GetString(), notion.GetProperty("group").GetString(), notion.GetProperty("available").GetBoolean())
                .Should().Be(("notion", "Docs", true));
            notion.GetProperty("credentialKinds").EnumerateArray().Select(k => k.GetString()).Should().Equal("Token");
            notion.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("key").GetString())
                .Should().Equal("mode", "page", "database", "filter", "sorts", "maxItems");

            var config = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/config");
            config.GetProperty("settings").GetProperty("connectors").GetProperty("available").EnumerateArray()
                .Select(t => t.GetString()).Should().Contain("Notion");
        }

        await using (var factory = Factory(new() { ["Sources:Notion:ClientId"] = "client", ["Sources:Notion:ClientSecret"] = "secret" }))
        {
            var notion = (await factory.SignedIn("user|olivia", "Olivia").GetFromJsonAsync<JsonElement>("/api/connectors")).EnumerateArray()
                .Single(d => d.GetProperty("type").GetString() == "Notion");
            notion.GetProperty("credentialKinds").EnumerateArray().Select(k => k.GetString()).Should().Equal("Token", "OAuth");
        }
    }

    [Fact]
    public async Task APastedToken_IsCheckedWithNotion_StoredEncrypted_AndNeverShownOrLogged()
    {
        await using var factory = Factory();
        var client = factory.SignedIn("user|olivia", "Olivia");

        var created = await client.PutAsJsonAsync(CredentialsPath, new { token = FakeNotion.Token });
        var refused = await client.PutAsJsonAsync(CredentialsPath, new { token = "ntn_refused-token" });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        (body.GetProperty("provider").GetString(), body.GetProperty("kind").GetString(), body.GetProperty("label").GetString(),
            body.GetProperty("account").GetString()).Should().Be(("notion", "Token", "Notion (Acme)", "Acme"));
        refused.StatusCode.Should().Be((HttpStatusCode)422);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString().Should().Be("credential-rejected");

        var stored = _accounts.Accounts.Should().ContainSingle().Subject;
        (stored.ExternalId, stored.Kind()).Should().Be(("e1e5a2c4-9f6b-4d3a-8a51-3c7f0b2d9e10", CredentialKind.Token));
        _accounts.Connected[stored.Id].Key.Should().Be(FakeNotion.Token);
        stored.Details.Should().NotContain(FakeNotion.Token);

        var listed = await client.GetStringAsync($"/api/workspaces/acme/projects/{_projectId}/credentials");
        foreach (var text in new[] { await created.Content.ReadAsStringAsync(), await refused.Content.ReadAsStringAsync(), listed })
            text.Should().NotContain(FakeNotion.Token).And.NotContain("ntn_refused-token");
        _logs.Messages.Should().NotContain(m => m.Contains(FakeNotion.Token) || m.Contains("ntn_refused-token"));
        _notion.Requests.Should().OnlyContain(r => r.RequestUri!.AbsolutePath == "/v1/users/me");
    }

    private sealed class OwnerAccess : IAccessControlService
    {
        private readonly Workspace _workspace = TestWorkspaces.Team();

        public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, string slug, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkspaceMembership?>(new WorkspaceMembership(_workspace, WorkspaceRole.Owner));

        public Task<WorkspaceMembership?> GetMembershipAsync(Guid userId, Guid workspaceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkspaceMembership?>(new WorkspaceMembership(_workspace, WorkspaceRole.Owner));

        public Task<ProjectMembership?> GetProjectAccessAsync(Guid userId, Guid projectId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ProjectMembership?>(new ProjectMembership(FakeAccessControl.ProjectWith(projectId, "Roadmap", _workspace.Id, userId), _workspace, WorkspaceRole.Owner));
    }

    /// <summary>Every log message, formatted, with its exception.</summary>
    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose() { }

        private sealed class Logger(CapturedLogs logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Messages.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
        }
    }
}
