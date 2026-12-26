using Arxtic.Application.Common;
using Arxtic.Domain.LiveSections;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections;

/// <summary>
/// Saving a change to sections that another writer may change at the same time (a run, a source check, Update now).
/// Each section has a concurrency token; when a save meets a newer version the repository reloads it, and the change
/// is applied again to what is there now.
/// </summary>
public static class SectionWrites
{
    public const int Tries = 3;

    /// <summary>
    /// As <see cref="SaveAsync(ILiveSectionRepository, IReadOnlyList{LiveSection}, Action{LiveSection}, CancellationToken)"/>,
    /// for a change that reads something first (a count), so each try reads it again.
    /// </summary>
    public static async Task SaveAsync(
        ILiveSectionRepository repository, IReadOnlyList<LiveSection> sections, Func<LiveSection, Task> change, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            foreach (var section in sections)
                await change(section);
            try
            {
                await repository.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (ConflictException) when (attempt < Tries)
            {
                // Reloaded by the repository: apply the change to the newer version.
            }
        }
    }

    /// <summary>
    /// For a request that read the section earlier (its access check, before a lock or a call to the collab service):
    /// applies <paramref name="change"/> to the section as stored now and saves, reading it again after a conflict (at
    /// most <see cref="Tries"/> times). Runs, source checks and sweeps write sections without the workspace's lock, so
    /// what the request read may be out of date when it saves. Returns the section saved.
    /// </summary>
    /// <exception cref="RuleException">404. The section is gone.</exception>
    /// <exception cref="ConflictException">It kept changing.</exception>
    public static async Task<LiveSection> SaveLatestAsync(
        ILiveSectionRepository repository, Guid sectionId, Func<LiveSection, Task> change, ILogger logger, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var section = await repository.GetLatestAsync(sectionId, cancellationToken)
                          ?? throw new RuleException(404, "Live section not found.");
            await change(section);
            try
            {
                await repository.SaveChangesAsync(cancellationToken);
                return section;
            }
            catch (ConflictException) when (attempt < Tries)
            {
                // Another writer saved it just now: read what it wrote and apply the change again.
                logger.LogInformation("Live section {SectionId} changed while a request saved it (try {Attempt}); applying the change again",
                    sectionId, attempt);
            }
        }
    }

    /// <summary>Applies <paramref name="change"/> to every section and saves, again after a conflict (at most <see cref="Tries"/> times).</summary>
    /// <exception cref="ConflictException">The sections kept changing.</exception>
    public static async Task SaveAsync(
        ILiveSectionRepository repository, IReadOnlyList<LiveSection> sections, Action<LiveSection> change, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            foreach (var section in sections)
                change(section);
            try
            {
                await repository.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (ConflictException) when (attempt < Tries)
            {
                // Reloaded by the repository: apply the change to the newer version.
            }
        }
    }
}
