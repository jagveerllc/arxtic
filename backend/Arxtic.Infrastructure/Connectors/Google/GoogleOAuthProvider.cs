using System.Text.Json;
using Arxtic.Application.Common;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Application.Google;
using Jagveer.Platform.Runtime.Outbound;
using Jagveer.Platform.Runtime.OutsideAccounts;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors.Google;

/// <summary>
/// Google's sign-in with its file picker (CONTRACTS C36.1): the person picks files there, and Arxtic may open those and no
/// others (<c>drive.file</c>, which Google combines with no other scope). <c>access_type=offline</c> and
/// <c>prompt=consent</c> bring a refresh token each time. The account is labelled with the person's name, never their
/// email address.
/// </summary>
public sealed class GoogleOAuthProvider(OutboundHttp http, TimeProvider time, IOptions<GoogleOptions> options)
    : OAuthProvider(http, time), IFilePicker
{
    public const string Scope = "https://www.googleapis.com/auth/drive.file";

    /// <summary>The most files taken from one trip to the picker.</summary>
    public const int MostPicked = 50;

    private const int MaxAnswerBytes = 64 * 1024;

    public override string Id => "google";

    public override string Name => "Google";

    protected override string? ClientId => options.Value.ClientId?.Trim();

    protected override string? ClientSecret => options.Value.ClientSecret?.Trim();

    protected override string AuthorizeUrl => options.Value.Authorize;

    protected override string TokenUrl => $"{options.Value.OAuth}/token";

    protected override string RevokeUrl => $"{options.Value.OAuth}/revoke";

    protected override string Scopes => Scope;

    protected override IEnumerable<KeyValuePair<string, string>> AuthorizeParameters =>
    [
        new("access_type", "offline"), new("prompt", "consent"), new("trigger_onepick", "true"), new("allow_multiple", "true"),
        new("mimetypes", string.Join(',', GoogleDriveReader.Pickable))
    ];

    /// <summary>The person who picked, as Drive knows them.</summary>
    public override async Task<OutsideProfile> DescribeAsync(OAuthTokens tokens, CancellationToken ct)
    {
        var about = await GetAsync($"{options.Value.Api}/drive/v3/about?fields={Uri.EscapeDataString("user(displayName,permissionId)")}", tokens, ct)
                    ?? throw new OAuthRefusedException("Google didn't say whose account it is.");
        return about.TryGetProperty("user", out var user) && Text(user, "permissionId") is { Length: <= 200 } id
            ? new OutsideProfile(id, Label(Text(user, "displayName")))
            : throw new OAuthRefusedException("Google's answer has no account ID.");
    }

    public async Task<IReadOnlyList<PickedFile>> PickedAsync(string? ids, OAuthTokens tokens, CancellationToken ct)
    {
        var files = new List<PickedFile>();
        foreach (var id in (ids ?? "").Split(',', StringSplitOptions.TrimEntries).Where(PickedFiles.IsId).Distinct().Take(MostPicked))
        {
            if (await GetAsync(GoogleDriveReader.FileUrl(options.Value, id), tokens, ct) is { } answer
                && GoogleDriveReader.Read(answer) is { } file && GoogleDriveReader.CanRead(file.MimeType))
                files.Add(new PickedFile(file.Id, TextCut.Prefix(file.Name, 200), file.MimeType, Clock.GetUtcNow()));
        }
        return files;
    }

    private async Task<JsonElement?> GetAsync(string url, OAuthTokens tokens, CancellationToken ct)
    {
        var response = await Http.SendAsync(new OutboundRequest(url)
        {
            Headers = [new("Authorization", $"Bearer {tokens.AccessToken}"), new("Accept", "application/json")],
            Timeout = SourceRequests.ProviderTimeout,
            MaxBytes = MaxAnswerBytes
        }, ct);
        return response.IsSuccess ? JsonSerializer.Deserialize<JsonElement>(response.Body) : null;
    }

    /// <summary>"Google (name)", unless the name is an email address.</summary>
    internal static string Label(string? name)
    {
        name = name is null ? "" : new string([.. name.Where(c => !char.IsControl(c))]).Trim();
        return name.Length == 0 || name.Contains('@') ? "Google" : $"Google ({TextCut.Prefix(name, 80).TrimEnd()})";
    }
}
