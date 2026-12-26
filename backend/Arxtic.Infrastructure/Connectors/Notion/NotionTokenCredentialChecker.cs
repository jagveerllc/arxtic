using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;

namespace Arxtic.Infrastructure.Connectors.Notion;

/// <summary>
/// Checks a pasted Notion internal integration token (CONTRACTS C37.1, C33.3) with one call, <c>GET /v1/users/me</c>.
/// The account is the bot's workspace, labelled <c>Notion (&lt;workspace&gt;)</c>. Notion refusing the token is 422
/// <c>credential-rejected</c>; nothing thrown holds the token or Notion's own answer.
/// </summary>
public sealed class NotionTokenCredentialChecker(NotionApi api) : ITokenCredentialChecker
{
    public ConnectorType Provider => ConnectorType.Notion;

    public async Task<OutsideProfile> CheckAsync(string token, JsonElement metadata, CancellationToken ct)
    {
        try
        {
            return await api.DescribeAsync(token, NotionApi.PaceKeyOf(token), ct);
        }
        catch (NotionApiException refused) when (refused.Refusal is NotionRefusal.Unauthorized or NotionRefusal.Forbidden)
        {
            throw new CredentialRejectedException(Provider, "Notion didn't accept the token");
        }
        catch (NotionApiException refused) when (refused.Refusal == NotionRefusal.RateLimited)
        {
            throw new SourceReadException("Notion is rate-limiting requests. Try again in a minute.");
        }
        catch (SourceReadException unexpected) when (unexpected is not NotionApiException)
        {
            // Notion answered, but not with an integration's bot user and its workspace.
            throw new CredentialRejectedException(Provider, "Notion's answer doesn't describe an integration's workspace");
        }
    }
}
