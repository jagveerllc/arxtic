using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;

namespace Arxtic.Infrastructure.Connectors.Linear;

/// <summary>
/// Checks a pasted Linear API key (CONTRACTS C39.2, C33.3) with one call,
/// <c>query { viewer { id organization { id name } } }</c>, sending the key as <c>Authorization: &lt;key&gt;</c>.
/// The account is the organization, labelled <c>Linear (&lt;organization&gt;)</c>. Linear refusing the key is 422
/// <c>credential-rejected</c>; nothing thrown holds the key or Linear's own answer.
/// </summary>
public sealed class LinearTokenCredentialChecker(LinearApi api) : ITokenCredentialChecker
{
    public ConnectorType Provider => ConnectorType.Linear;

    public async Task<OutsideProfile> CheckAsync(string token, JsonElement metadata, CancellationToken ct)
    {
        try
        {
            return await api.ViewerAsync(LinearApi.Authorization(CredentialKind.Token, token), ct);
        }
        catch (LinearApiException refused) when (refused.Refusal is LinearRefusal.Unauthenticated or LinearRefusal.Forbidden)
        {
            throw new CredentialRejectedException(Provider, "Linear didn't accept the API key");
        }
        catch (LinearApiException refused) when (refused.Refusal == LinearRefusal.RateLimited)
        {
            throw new SourceReadException("Linear is rate-limiting requests. Try again in a minute.");
        }
    }
}
