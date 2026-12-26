using Arxtic.Application.Collaboration;
using Arxtic.Application.Documents;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Arxtic.Application.LiveSections.Suggestions;

/// <summary>What the editor marks a person's typing with in suggesting mode.</summary>
public sealed record PersonSuggestionView(Guid SuggestionId);

/// <summary>
/// Enters suggesting mode (CONTRACTS C20.4), for anyone at Suggest or above, also through the shared route (no slug): the
/// caller's open suggestion on the document (pending, nothing of it resolved yet), or a new one: author kind Person, no
/// section, no blocks. Either way it is registered with the collab service (C20.3), so the marks the caller's editor
/// writes with its ID are kept; a collab service that can't be reached answers 502 <c>collab-unavailable</c> (a new
/// suggestion stays, and goes after a day if it never holds a block).
/// </summary>
public sealed record StartPersonSuggestionCommand(string Sub, string? WorkspaceSlug, Guid DocumentId) : IRequest<PersonSuggestionView>;

public sealed class StartPersonSuggestionCommandValidator : AbstractValidator<StartPersonSuggestionCommand>
{
    public StartPersonSuggestionCommandValidator()
    {
        RuleFor(x => x.Sub).NotEmpty();
        RuleFor(x => x.WorkspaceSlug).NotEmpty().When(x => x.WorkspaceSlug is not null);
        RuleFor(x => x.DocumentId).NotEmpty();
    }
}

public sealed class StartPersonSuggestionCommandHandler(
    IDocumentAccessResolver resolver,
    ISuggestionRepository suggestions,
    ICollabClient collab,
    TimeProvider time,
    ILogger<StartPersonSuggestionCommandHandler> logger) : IRequestHandler<StartPersonSuggestionCommand, PersonSuggestionView>
{
    public async Task<PersonSuggestionView> Handle(StartPersonSuggestionCommand request, CancellationToken cancellationToken)
    {
        var caller = await CollaborationAccess.RequireAsync(
            resolver, request.Sub, request.WorkspaceSlug, request.DocumentId, DocumentAccessLevel.Suggest, cancellationToken);
        var suggestion = await suggestions.FindOpenForPersonAsync(caller.Document.Id, caller.User.Id, cancellationToken);
        if (suggestion is null)
        {
            suggestion = Suggestion.ForPerson(Guid.NewGuid(), caller.Workspace.Id, caller.Document.Id, caller.User.Id,
                UserRef.From(caller.User).Name, time.GetUtcNow().UtcDateTime);
            await suggestions.AddAsync(suggestion, cancellationToken);
            await suggestions.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Started person suggestion {SuggestionId} on document {DocumentId}", suggestion.Id, caller.Document.Id);
        }

        try
        {
            await CollabCalls.RetryAsync(ct => collab.RegisterSuggestionAsync(caller.Document.Id, suggestion.Id, caller.User.Id, ct), cancellationToken);
        }
        catch (CollabRequestException refusal)
        {
            throw refusal.ToProblem();
        }
        return new PersonSuggestionView(suggestion.Id);
    }
}

/// <summary>
/// Follows people's suggestions in documents that changed lately (CONTRACTS C20.4): their blocks and edits from the
/// stored projection, with <c>ChangesWaiting</c> when they hold new blocks. A person's suggestion that never held a
/// block is deleted <see cref="EmptyFor"/> after it was made; one whose marks all went is the orphan sweep's.
/// </summary>
public sealed class PersonSuggestionSweep(
    ISuggestionRepository suggestions,
    IDocumentRepository documents,
    PersonSuggestions people,
    TimeProvider time,
    ILogger<PersonSuggestionSweep> logger) : IScheduledSweep
{
    public const int BatchSize = 500;

    /// <summary>Documents whose projection changed this recently are followed (a few sweeps' worth, for a slow worker).</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>How long a person's suggestion that never held a block is kept.</summary>
    public static readonly TimeSpan EmptyFor = TimeSpan.FromHours(24);

    public string Name => "people's suggestions";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var changed = await suggestions.ListPendingForPeopleInChangedDocumentsAsync(now - Window, BatchSize, cancellationToken);
        var empty = await suggestions.ListEmptyForPeopleAsync(now - EmptyFor, BatchSize, cancellationToken);
        var deleted = 0;
        foreach (var group in changed.Concat(empty).DistinctBy(s => s.Id).GroupBy(s => s.DocumentId))
        {
            try
            {
                var document = await documents.GetByIdAsync(group.Key, cancellationToken);
                var projection = await documents.GetProjectionAsync(group.Key, cancellationToken);
                if (document is null || projection is null)
                    continue;
                await people.FollowAsync(document, group.ToList(), projection, notify: true, cancellationToken);
                var abandoned = group.Where(s => s.IsPending && s.Edits.Count == 0 && s.CreatedAt < now - EmptyFor).ToList();
                foreach (var suggestion in abandoned)
                    suggestions.Remove(suggestion);
                if (abandoned.Count > 0)
                {
                    await suggestions.SaveChangesAsync(cancellationToken);
                    deleted += abandoned.Count;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't follow the people's suggestions on document {DocumentId}", group.Key);
            }
        }
        if (deleted > 0)
            logger.LogInformation("Deleted {Count} people's suggestions that never held a block", deleted);
    }
}
