using System.Text.Json;
using System.Text.Json.Nodes;
using Arxtic.Application.Agents;
using Arxtic.Application.Tools;
using ModelContextProtocol.Protocol;

namespace Arxtic.Api.Mcp;

/// <summary>
/// Only explicitly reviewed MCP tools can be called with a workspace-bound connection. The tool also enforces
/// its permission at invocation, including any extra scopes required by the supplied arguments.
/// </summary>
internal static class ConnectorTools
{
    private static readonly Dictionary<string, string> Titles = new()
    {
        ["list_projects"] = "List projects",
        ["list_documents"] = "List documents",
        ["search"] = "Search Arxtic",
        ["find_passages"] = "Find passages in documents",
        ["read_document"] = "Read a document",
        ["list_suggestions"] = "List suggested edits",
        ["list_comments"] = "List comments",
        ["list_sources"] = "List project sources",
        ["section_status"] = "Check a live section",
        ["list_templates"] = "Browse live document templates",
        ["list_versions"] = "View document history",
        ["read_version"] = "Read a previous version",
        ["comment"] = "Add a comment",
        ["reply"] = "Reply to a comment",
        ["create_project"] = "Create a project",
        ["create_document"] = "Create a document",
        ["propose_edits"] = "Suggest edits for review",
        ["apply_edits"] = "Apply document edits",
        ["accept_suggestion"] = "Accept a suggested edit",
        ["reject_suggestion"] = "Reject a suggested edit",
        ["add_source"] = "Add a web page or RSS feed",
        ["create_live_section"] = "Create a live section",
        ["update_live_section"] = "Change a live section",
        ["run_section"] = "Refresh a live section"
    };

    public static bool Visible(IArxticTool tool, ToolScope held) => Titles.ContainsKey(tool.Name) && tool.Allows(held);

    private static JsonObject OAuthMetadata(IArxticTool tool, ToolScope held)
    {
        var required = tool.Name == "create_document" && held.HasFlag(ToolScope.Apply) ? ToolScope.Apply : tool.Scope;
        var scopes = AgentScopes.Names(ToolScope.Read | required).Select(s => AgentScopes.OAuthPrefix + s);
        var meta = new JsonObject
        {
            ["securitySchemes"] = JsonSerializer.SerializeToNode(new[] { new { type = "oauth2", scopes } })
        };
        if (tool.Name == "read_document")
        {
            meta["ui"] = new JsonObject { ["resourceUri"] = DocumentPreview.Uri };
            meta["openai/outputTemplate"] = DocumentPreview.Uri;
        }
        return meta;
    }

    public static Tool Describe(IArxticTool tool, ToolScope held, bool delegated)
    {
        var read = tool.Scope == ToolScope.Read;
        var schema = tool.InputSchema;
        var description = tool.Description;
        var templates = held.HasFlag(ToolScope.Manage | ToolScope.Apply);
        if (tool.Name == "create_document")
        {
            description = held.HasFlag(ToolScope.Apply)
                ? "Creates a document with the supplied Markdown as its content."
                : "Creates an empty document with the supplied Markdown as a suggestion for review.";
            if (templates)
                description += " Or choose a template from list_templates and fill its public web or feed inputs. " +
                    "Templates may start scheduled updates that use the workspace's AI allowance.";
            else
            {
                var input = JsonNode.Parse(schema.GetRawText())!;
                var fields = input["properties"]!.AsObject();
                foreach (var key in new[] { "templateKey", "inputs", "timezone" }) fields.Remove(key);
                schema = JsonSerializer.SerializeToElement(input);
            }
        }
        if (tool.Name == "add_source")
            description += " Only use public addresses. Never submit credentials or signed links.";
        if (tool.Name is "update_live_section" or "create_live_section" or "run_section")
            description += " Automatic changes also require permission to apply edits. Updates may consume AI allowance.";

        return new Tool
        {
            Name = tool.Name, Title = Titles[tool.Name], Description = description, InputSchema = schema,
            OutputSchema = tool.OutputSchema, Meta = delegated ? OAuthMetadata(tool, held) : null,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = read, IdempotentHint = read,
                DestructiveHint = tool.Name is "apply_edits" or "accept_suggestion" or "reject_suggestion" or "update_live_section" or "run_section",
                OpenWorldHint = tool.Scope == ToolScope.Manage || tool.Name == "create_document" && templates
            }
        };
    }
}
