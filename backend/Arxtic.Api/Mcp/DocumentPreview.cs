using System.Text.Json.Nodes;
using Arxtic.Application.Common;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Arxtic.Api.Mcp;

internal static class DocumentPreview
{
    public const string Uri = "ui://arxtic/document.html";
    private const string Mime = "text/html;profile=mcp-app";

    /// <summary>Stands for the app's origin (<c>App:PublicUrl</c>) in Document.html until the resource is served.</summary>
    public const string OriginToken = "__APP_ORIGIN__";

    public static ValueTask<ListResourcesResult> ListAsync(RequestContext<ListResourcesRequestParams> context, CancellationToken ct) =>
        ValueTask.FromResult(new ListResourcesResult
        {
            Resources = context.User!.IsConnection()
                ? [new Resource { Uri = Uri, Name = "document", Title = "Arxtic document preview", MimeType = Mime }]
                : []
        });

    public static ValueTask<ReadResourceResult> ReadAsync(RequestContext<ReadResourceRequestParams> context, CancellationToken ct)
    {
        if (context.Params?.Uri != Uri || !context.User!.IsConnection())
            throw new McpProtocolException("Resource not found.", McpErrorCode.ResourceNotFound);
        var origin = context.Services!.GetRequiredService<IOptions<AppOptions>>().Value.PublicUrl.TrimEnd('/');
        using var stream = typeof(DocumentPreview).Assembly.GetManifestResourceStream("Arxtic.Api.Mcp.Document.html")!;
        using var reader = new StreamReader(stream);
        var preview = new TextResourceContents
        {
            Uri = Uri, MimeType = Mime, Text = reader.ReadToEnd().Replace(OriginToken, origin, StringComparison.Ordinal),
            Meta = new JsonObject
            {
                ["ui"] = new JsonObject
                {
                    ["domain"] = origin,
                    ["csp"] = new JsonObject { ["connectDomains"] = new JsonArray(), ["resourceDomains"] = new JsonArray() }
                },
                ["openai/widgetDomain"] = origin,
                ["openai/widgetCSP"] = new JsonObject { ["connect_domains"] = new JsonArray(), ["resource_domains"] = new JsonArray() },
                ["openai/widgetDescription"] = "Preview document text and open the original in Arxtic."
            }
        };
        return ValueTask.FromResult(new ReadResourceResult { Contents = [preview] });
    }
}
