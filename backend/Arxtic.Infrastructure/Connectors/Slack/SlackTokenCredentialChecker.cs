using System.Text.Json;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Runtime.OutsideAccounts;

namespace Arxtic.Infrastructure.Connectors.Slack;

/// <summary>
/// Checks a pasted Slack bot token (CONTRACTS C38.1, C33.3): it must be a bot token (<c>xoxb-</c>; a user token,
/// <c>xoxp-</c>, is refused before anything is sent), and <c>auth.test</c> must accept it and name a bot. The account is
/// the team, labelled <c>Slack (&lt;team&gt;)</c>, with <c>{teamDomain, botUserId}</c>. A refusal is 422
/// <c>credential-rejected</c>; nothing thrown holds the token or Slack's own answer.
/// </summary>
public sealed class SlackTokenCredentialChecker(SlackApi api) : ITokenCredentialChecker
{
    public ConnectorType Provider => ConnectorType.Slack;

    public async Task<OutsideProfile> CheckAsync(string token, JsonElement metadata, CancellationToken ct)
    {
        if (token.StartsWith("xoxp-", StringComparison.Ordinal))
            throw new CredentialRejectedException(Provider, "this is a user token; paste the app's bot token (xoxb-)");
        if (!token.StartsWith("xoxb-", StringComparison.Ordinal))
            throw new CredentialRejectedException(Provider, "a Slack bot token starts with xoxb-");
        try
        {
            return await api.DescribeAsync(token, ct);
        }
        catch (SlackApiException refused) when (refused.Refusal is SlackRefusal.Unauthorized or SlackRefusal.NoAccess)
        {
            throw new CredentialRejectedException(Provider, $"Slack didn't accept the token ({refused.Error ?? "401"})");
        }
        catch (SlackApiException refused) when (refused.Refusal == SlackRefusal.RateLimited)
        {
            throw new SourceReadException("Slack is rate-limiting requests. Try again in a minute.");
        }
    }
}
