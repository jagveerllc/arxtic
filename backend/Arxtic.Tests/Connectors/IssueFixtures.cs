using System.Net;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Infrastructure.Connectors.Platform;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// The connector stub's Jira, Confluence and Linear fixtures (test/connector-stub/fixtures/, CONTRACTS C41.4), linked into the
/// test output, and helpers to answer with them.
/// </summary>
internal static class IssueFixtures
{
    public static string Read(string provider, string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Connectors", "Fixtures", provider, name));

    public static JsonElement Json(string provider, string name)
    {
        using var document = JsonDocument.Parse(Read(provider, name));
        return document.RootElement.Clone();
    }

    public static HttpResponseMessage Answer(string json, HttpStatusCode status = HttpStatusCode.OK, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
            response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    public static FakeHttpMessageHandler Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(respond);
}
