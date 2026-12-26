using Arxtic.Application.Common;
using Arxtic.Domain.Sources;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Sources.InboundEmail;

/// <summary>
/// Each InboundEmail source's address (CONTRACTS C40.1, C40.4): a random token, looked up by its SHA-256 and kept
/// encrypted so editors can see the address again. Rotating replaces the
/// token, and the old address stops at once.
/// </summary>
public sealed class InboundAddresses(
    IInboundEmailStore store,
    AppSecret app,
    IOptions<InboundEmailOptions> options,
    TimeProvider time,
    ILogger<InboundAddresses> logger)
{
    /// <summary>Gives the source an address: a new token, or a fresh one when it has one already. Returns the address.</summary>
    public async Task<string> AssignAsync(Guid sourceId, CancellationToken ct)
    {
        var template = RequireOn();

        var token = InboundAddressTemplate.NewToken();
        var hash = InboundAddressTemplate.Hash(token);
        var envelope = app.Seal(StoredSecrets.InboundAddress, sourceId, token);
        var now = time.GetUtcNow().UtcDateTime;
        var address = await store.GetAddressAsync(sourceId, ct);
        if (address is null)
            await store.AddAddressAsync(new InboundAddress(sourceId, hash, envelope, now), ct);
        else
            address.Rotate(hash, envelope, now);
        await store.SaveChangesAsync(ct);

        logger.LogInformation(address is null ? "Inbound address created for source {SourceId}" : "Inbound address of source {SourceId} rotated", sourceId);
        return template.Address(token);
    }

    /// <summary>
    /// The addresses of these sources, for people who may edit them: only those that have one and whose token
    /// decrypts. Empty while inbound email is off.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, string>> DisplayAsync(IReadOnlyCollection<Guid> sourceIds, CancellationToken ct)
    {
        if (!options.Value.Enabled || sourceIds.Count == 0)
            return new Dictionary<Guid, string>();
        var template = options.Value.Template;
        var addresses = await store.ListAddressesAsync(sourceIds, ct);
        var shown = new Dictionary<Guid, string>();
        foreach (var (sourceId, address) in addresses)
        {
            if (Token(address) is { } token)
                shown[sourceId] = template.Address(token);
        }
        return shown;
    }

    /// <summary>The token of <paramref name="address"/>, or null when it can't be read.</summary>
    private string? Token(InboundAddress address)
    {
        if (app.Open(StoredSecrets.InboundAddress, address.SourceId, address.TokenCiphertext) is { } token)
            return token;
        logger.LogWarning("The inbound address of source {SourceId} doesn't decrypt; rotate it to make a new one", address.SourceId);
        return null;
    }

    private InboundAddressTemplate RequireOn() =>
        options.Value.Enabled ? options.Value.Template : throw new InboundEmailOffException();
}

/// <summary>Inbound email isn't set up on this server: a 404 on its routes, and a refused InboundEmail source.</summary>
public sealed class InboundEmailOffException()
    : ProblemException("not-found", 404, "Not found", "Inbound email isn't set up on this server.");
