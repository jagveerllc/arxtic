using Jagveer.Platform.Contracts;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Tools;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arxtic.Application.Authorization;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Tools;

/// <summary>What every tool needs: the mediator, the caller's membership check, the bounds and the audit log.</summary>
public sealed class ToolServices(
    IMediator mediator,
    IUserRepository users,
    IAccessControlService access,
    IOptions<ToolsOptions> options,
    ILogger<ToolServices> logger)
{
    public IMediator Mediator { get; } = mediator;
    public IUserRepository Users { get; } = users;
    public IAccessControlService Access { get; } = access;
    public ToolsOptions Options { get; } = options.Value;
    public ILogger Logger { get; } = logger;
}

/// <summary>
/// A tool's answer before it is bounded: its structured value (serialized with <see cref="ArxticTool{TInput}.Json"/>),
/// and its text, when it isn't the structured value as JSON.
/// </summary>
public sealed record ToolOutput(object Structured, string? Text = null, bool Truncated = false, string? NextCursor = null);

/// <summary>
/// The shared steps of every tool (CONTRACTS C26.1): the scope first (<c>insufficient-scope</c>), then the caller must
/// be a member of the workspace (guests have no tools; a removed member is <c>not-found</c>), then the input must fit
/// the tool's schema (<c>invalid-input</c>). The tool then sends the API's own commands and queries as the caller, so
/// their access checks, entitlements and limits apply unchanged, and their exceptions become <see cref="ToolException"/>
/// codes (<see cref="ToolErrorMap"/>). The result is at most <c>Tools:MaxResultBytes</c>. Every call is logged with the
/// tool, user, workspace, key, outcome and time, never its input or output.
/// </summary>
public abstract class ArxticTool<TInput>(ToolServices services) : IArxticTool where TInput : class
{
    /// <summary>
    /// camelCase, enums as strings, nulls written: the tools' JSON both ways. Text other than JSON's own syntax isn't
    /// escaped (a result is JSON for a client, never HTML), so a result's size is its text's.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    protected ToolServices Services { get; } = services;

    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract ToolScope Scope { get; }
    public abstract JsonElement InputSchema { get; }
    public abstract JsonElement OutputSchema { get; }

    public virtual IReadOnlyList<ToolClient> Clients =>
        Scope == ToolScope.Read ? [ToolClient.Mcp, ToolClient.Assistant] : [ToolClient.Mcp];

    /// <summary>Whether a caller with <paramref name="scopes"/> may call the tool: by default, they include <see cref="Scope"/>.</summary>
    public virtual bool Allows(ToolScope scopes) => scopes.HasFlag(Scope);

    /// <summary>The most a result may hold, structured and text together.</summary>
    protected int MaxResultBytes => Services.Options.MaxResultBytes;

    public async Task<ToolResult> InvokeAsync(ToolCaller caller, JsonElement input, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try
        {
            if (!Allows(caller.Scopes))
                throw new ToolException(ToolErrors.InsufficientScope, $"{Name} needs the {Scope.ToString().ToLowerInvariant()} scope.");
            await RequireMemberAsync(caller, cancellationToken);
            var parsed = Parse(input);
            var output = await ExecuteAsync(caller, parsed, cancellationToken);
            return Bound(output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var refusal = ToolErrorMap.From(ex);
            outcome = refusal.Code;
            if (refusal.Code == ToolErrors.Internal)
                Services.Logger.LogError(ex, "Tool {Tool} failed for user {UserId} in workspace {WorkspaceId}", Name, caller.UserId, caller.WorkspaceId);
            throw refusal;
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            Services.Logger.LogInformation(
                "Tool {Tool} ({Client}) by user {UserId} in workspace {WorkspaceId}, key {ApiKeyId}: {Outcome} in {Milliseconds} ms",
                Name, caller.Client, caller.UserId, caller.WorkspaceId, caller.ApiKeyId, outcome,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>The tool's work, for a member with the scope and an input that fits the schema.</summary>
    protected abstract Task<ToolOutput> ExecuteAsync(ToolCaller caller, TInput input, CancellationToken cancellationToken);

    /// <summary>
    /// The caller is still a member of the workspace (any role), and it is the workspace the caller was made for. A
    /// guest, a removed member or a deleted workspace is not found.
    /// </summary>
    private async Task RequireMemberAsync(ToolCaller caller, CancellationToken cancellationToken)
    {
        var member = await WorkspaceAccess.RequireAsync(
            Services.Users, Services.Access, caller.Sub, caller.WorkspaceSlug, WorkspacePermission.Read, cancellationToken);
        if (member.Workspace.Id != caller.WorkspaceId || member.User.Id != caller.UserId)
            throw new RuleException(404, "Workspace not found.");
    }

    private TInput Parse(JsonElement input)
    {
        // A tool without arguments may be called with none.
        if (input.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            input = JsonSerializer.SerializeToElement(new { });
        if (ToolSchema.FindError(input, InputSchema) is { } error)
            throw new ToolException(ToolErrors.InvalidInput, error);
        try
        {
            return input.Deserialize<TInput>(Json) ?? throw new ToolException(ToolErrors.InvalidInput, "input: must be an object");
        }
        catch (JsonException ex)
        {
            throw new ToolException(ToolErrors.InvalidInput, $"input: {ex.Message}");
        }
    }

    private ToolResult Bound(ToolOutput output)
    {
        var structured = JsonSerializer.SerializeToElement(output.Structured, Json);
        var text = output.Text ?? structured.GetRawText();
        // Each tool fits its output to the bound; one that didn't is a bug, never a big answer.
        if (SizeOf(structured, text) > MaxResultBytes)
            throw new ToolException(ToolErrors.Internal, $"Tool {Name} built a result over {MaxResultBytes} bytes.");
        return new ToolResult(structured, text, output.Truncated, output.NextCursor);
    }

    /// <summary>The bytes a result takes: its structured JSON and its text, in UTF-8.</summary>
    public static int SizeOf(JsonElement structured, string text) =>
        Encoding.UTF8.GetByteCount(structured.GetRawText()) + Encoding.UTF8.GetByteCount(text);

    /// <summary>The bytes a value takes as JSON, twice when its text is that same JSON.</summary>
    protected static int JsonSize(object value, bool textToo = true)
    {
        var size = JsonSerializer.SerializeToUtf8Bytes(value, Json).Length;
        return textToo ? size * 2 : size;
    }

    /// <summary>
    /// The longest prefix of <paramref name="items"/> (at most <paramref name="maxItems"/>) whose result, built by
    /// <paramref name="shape"/> (with whether some were left out), fits the bound; <c>Truncated</c> when some were.
    /// </summary>
    protected ToolOutput FitList<T>(IReadOnlyList<T> items, int maxItems, Func<IReadOnlyList<T>, bool, object> shape)
    {
        var count = FitCount(items, maxItems, shape);
        var cut = count < items.Count;
        return new ToolOutput(shape(Prefix(items, count), cut), Truncated: cut);
    }

    /// <summary>How many of <paramref name="items"/> (at most <paramref name="maxItems"/>) fit the bound in <paramref name="shape"/>.</summary>
    protected int FitCount<T>(IReadOnlyList<T> items, int maxItems, Func<IReadOnlyList<T>, bool, object> shape)
    {
        var count = Math.Min(items.Count, maxItems);
        if (JsonSize(shape(Prefix(items, count), count < items.Count)) <= MaxResultBytes)
            return count;
        // The most that fit, by binary search (the result shrinks with fewer items).
        int low = 0, high = count;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (JsonSize(shape(Prefix(items, mid), true)) <= MaxResultBytes)
                low = mid;
            else
                high = mid - 1;
        }
        return low;
    }

    /// <summary>
    /// The longest page, of at most <paramref name="limit"/> items, whose result fits the bound: one that doesn't is read
    /// again with fewer, so that its cursor goes on after the last item shown. Null when not even one item fits.
    /// </summary>
    protected async Task<ListPage<T>?> FitPageAsync<T>(int limit, Func<int, Task<ListPage<T>>> read, Func<ListPage<T>, object> shape)
    {
        while (true)
        {
            var page = await read(limit);
            var fit = FitCount(page.Items, page.Items.Count, (items, _) => shape(page.With(items)));
            if (fit == page.Items.Count)
                return page;
            if (fit == 0)
                return null;
            limit = fit;
        }
    }

    private static IReadOnlyList<T> Prefix<T>(IReadOnlyList<T> items, int count) => count == items.Count ? items : items.Take(count).ToList();

    /// <summary>The text cut to <paramref name="maxBytes"/> UTF-8 bytes, never inside a surrogate pair; and whether it was cut.</summary>
    public static (string Text, bool Cut) CutToBytes(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return (text, false);
        var bytes = 0;
        var end = 0;
        while (end < text.Length)
        {
            var width = char.IsHighSurrogate(text[end]) && end + 1 < text.Length && char.IsLowSurrogate(text[end + 1]) ? 2 : 1;
            var size = Encoding.UTF8.GetByteCount(text.AsSpan(end, width));
            if (bytes + size > maxBytes)
                break;
            bytes += size;
            end += width;
        }
        return (text[..end], true);
    }
}
