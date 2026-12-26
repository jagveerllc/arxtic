using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Api.SignIn;
using Arxtic.Application.Common;
using Arxtic.Application.Tools;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Arxtic.Api.Mcp;

/// <summary>
/// The MCP server's tools (CONTRACTS C27.1): every tool the registry makes for MCP (C26), called for the person an API key or
/// a connected assistant acts for. The tools check scopes, membership and access themselves.
/// <list type="bullet">
/// <item>A result's <c>structuredContent</c> is the tool's structured answer and its text the tool's text.</item>
/// <item>A refusal is an <c>isError</c> result, <c>"&lt;code&gt;: &lt;message&gt;"</c>, so the model can read it and try
/// again; an unknown tool is a protocol error.</item>
/// </list>
/// </summary>
internal static class McpTools
{
    public static async ValueTask<ListToolsResult> ListAsync(RequestContext<ListToolsRequestParams> context, CancellationToken ct)
    {
        var services = context.Services!;
        ToolCaller caller;
        try
        {
            caller = await services.GetRequiredService<AgentCallers>().FindAsync(context.User!, ct);
        }
        catch (ProblemException refusal)
        {
            throw new McpProtocolException(refusal.Message, McpErrorCode.InvalidRequest);
        }
        var delegated = context.User!.IsConnection();
        return new ListToolsResult
        {
            Tools = [.. services.GetRequiredService<IToolRegistry>().For(ToolClient.Mcp)
                .Where(tool => ConnectorTools.Visible(tool, caller.Scopes))
                .Select(tool => ConnectorTools.Describe(tool, caller.Scopes, delegated))]
        };
    }

    public static async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> context, CancellationToken ct)
    {
        var services = context.Services!;
        var name = context.Params?.Name ?? string.Empty;
        var tool = services.GetRequiredService<IToolRegistry>().For(ToolClient.Mcp).FirstOrDefault(t => t.Name == name)
                   ?? throw new McpProtocolException($"Unknown tool: '{name}'.", McpErrorCode.InvalidParams);
        var arguments = new Dictionary<string, JsonElement>(context.Params?.Arguments ?? new Dictionary<string, JsonElement>(), StringComparer.Ordinal);
        try
        {
            var caller = await services.GetRequiredService<AgentCallers>().FindAsync(context.User!, ct);
            if (!ConnectorTools.Visible(tool, caller.Scopes))
                return Refused(ToolErrors.InsufficientScope, "This tool is not available with the current connection.");
            var result = await tool.InvokeAsync(caller, JsonSerializer.SerializeToElement(arguments), ct);
            string? url = null;
            if (context.User!.IsConnection())
            {
                Guid? document = name switch
                {
                    "read_document" => result.Structured.GetProperty("id").GetGuid(),
                    "create_document" => result.Structured.GetProperty("documentId").GetGuid(),
                    "apply_edits" or "propose_edits" or "read_version" => arguments["documentId"].GetGuid(),
                    _ => null
                };
                if (document is not null)
                    url = services.GetRequiredService<IOptions<AppOptions>>().Value
                        .BuildUrl($"/w/{Uri.EscapeDataString(caller.WorkspaceSlug)}/d/{document:D}");
            }
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = url is null ? result.Text : $"{result.Text}\n\nOpen in Arxtic: {url}" }],
                Meta = url is null ? null : new JsonObject { ["documentUrl"] = url },
                StructuredContent = result.Structured
            };
        }
        catch (ToolException refusal)
        {
            return Refused(refusal.Code, refusal.Message);
        }
        catch (ProblemException refusal)
        {
            return Refused(refusal.Code, refusal.Message);
        }
    }

    private static CallToolResult Refused(string code, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"{code}: {message}" }]
    };
}
