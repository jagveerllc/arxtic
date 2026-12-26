using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.Documents;

/// <summary>
/// Deletes for good what has been in the trash for <see cref="Kept"/>, and finishes permanent deletions that stopped after
/// their claim (a worker or API process stopped, the object store was down): one claimed more than <see cref="Grace"/> ago
/// is done again (<see cref="DocumentPurge"/> is idempotent). At most <see cref="BatchSize"/> a sweep. One that fails is
/// tried again after <see cref="Grace"/>, and doesn't hold up the others.
/// </summary>
public sealed class DocumentPurgeSweep(
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<DocumentPurgeSweep> logger) : IScheduledSweep
{
    public const int BatchSize = 20;

    /// <summary>How long a document in the trash can be restored.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    /// <summary>How long a claimed purge may run before the sweep takes it over.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    public string Name => "document purge";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        for (var i = 0; i < BatchSize; i++)
        {
            // A failed delete must not leave tracked changes for the next document to save.
            await using var scope = scopes.CreateAsyncScope();
            var documents = scope.ServiceProvider.GetRequiredService<IDocumentRepository>();
            var now = time.GetUtcNow().UtcDateTime;
            if (await documents.ClaimPurgeDueAsync(now, now - Kept, now - Grace, cancellationToken) is not { } id)
                break;
            try
            {
                if (await documents.GetByIdAsync(id, cancellationToken) is { Purging: true } document)
                    await scope.ServiceProvider.GetRequiredService<DocumentPurge>().DeleteAsync(document, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't delete document {DocumentId} for good", id);
            }
        }
    }
}
