using System.Globalization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Entitlements;
using Arxtic.Application.LiveSections;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Application.Worker;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Jagveer.Platform.Accounts.Client;
using Jagveer.Platform.Contracts.Accounts;
using Jagveer.Platform.Runtime.SignIn;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Application.Documents.Reports;

/// <summary>
/// Makes the weekly reports that are due (CONTRACTS C12.4): a version of the document as it is, told to its readers in
/// their notifications and by email, and to the project's channel. One that fails is tried again every few minutes for a
/// day. A document in the trash, in an archived project or in a workspace whose plan lacks Arxtic waits for its next slot.
/// </summary>
public sealed class WeeklyReportSweep(
    IWeeklyReportRepository reports,
    IDocumentRepository documents,
    IDocumentVersionRepository versions,
    IProjectRepository projects,
    IWorkspaceRepository workspaces,
    ISuggestionRepository suggestions,
    IUserRepository users,
    WorkspaceRefresh refresh,
    IDocumentAccessResolver access,
    ICollabClient collab,
    NotificationSender notifications,
    ProjectPosts posts,
    EmailClient email,
    IOptions<AppOptions> app,
    TimeProvider time,
    ILogger<WeeklyReportSweep> logger) : IScheduledSweep
{
    private const int BatchSize = 50;
    private const string First = "It's the first one. The next ones say what changed.";

    /// <summary>How long the worker that took a report has for it, before it is tried again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(1);

    public string Name => "weekly reports";

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var report in await reports.ListDueAsync(now, BatchSize, cancellationToken))
        {
            try
            {
                if (!await reports.TryMoveAsync(report.DocumentId, report.NextAt, now + RetryAfter, cancellationToken))
                    continue;
                var slot = report.Rhythm.LatestSlot(now)!.Value;
                if (now - slot < GiveUpAfter)
                    await SendAsync(report, slot, cancellationToken);
                await reports.TryMoveAsync(report.DocumentId, now + RetryAfter, report.Rhythm.NextSlot(slot.AddMinutes(1))!.Value, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Couldn't make the weekly report of document {DocumentId}. It is tried again", report.DocumentId);
            }
        }
    }

    private async Task SendAsync(WeeklyReport report, DateTime slot, CancellationToken cancellationToken)
    {
        if (await documents.GetByIdAsync(report.DocumentId, cancellationToken) is not { IsTrashed: false } document
            || await projects.GetByIdAsync(document.ProjectId, cancellationToken) is not { ArchivedAt: null })
            return;
        var people = await users.GetByIdsAsync(report.ReaderUserIds, cancellationToken);
        foreach (var user in people)
            await refresh.RefreshAsync(user.Sub, cancellationToken);
        if (await workspaces.GetByIdAsync(document.WorkspaceId, cancellationToken) is not { } workspace || !workspace.PlanAt(time).Included)
            return;

        var readers = new List<User>();
        foreach (var user in people)
            if (await access.ResolveAsync(user.Sub, document.Id, cancellationToken) is { IsGuest: false })
                readers.Add(user);

        var day = TimeZoneInfo.ConvertTimeFromUtc(slot, TimeZoneInfo.FindSystemTimeZoneById(report.TimeZone)).ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
        var title = $"{document.Title}: report of {day}";
        var made = await versions.ListReportsAsync(document.Id, 2, cancellationToken);
        // An earlier attempt made it already when it failed later on.
        if (made.Count == 0 || made[0].CreatedAt < slot)
        {
            await collab.MakeReportAsync(document.Id, $"Report of {day}", cancellationToken);
            made = await versions.ListReportsAsync(document.Id, 2, cancellationToken);
        }
        if (report.ToldVersionId != made[0].Id)
        {
            await notifications.TrySendAsync(readers.Select(reader => new NotificationDraft(document.WorkspaceId, reader.Id,
                NotificationKind.WeeklyReport, NotificationSubject.Document(document.Id), title, made[0].Summary ?? First)).ToList(), cancellationToken);
            await posts.PostAsync(document, SectionEvents.Report, title, made[0].Summary ?? First, Query(made[0]),
                new PostedItem(VersionId: made[0].Id), cancellationToken);
            await reports.SetToldAsync(document.Id, made[0].Id, cancellationToken);
            logger.LogInformation("Made the weekly report of document {DocumentId} for {Count} people", document.Id, readers.Count);
        }

        // Accounts sends one email for each key, so trying again tells nobody twice.
        var changes = made.Count < 2 ? [] : await suggestions.ListAppliedAsync([document.Id], made[1].CreatedAt, made[0].CreatedAt, cancellationToken);
        foreach (var reader in readers)
            await email.SendAsync(new AppEmail(reader.Sub, EmailKind.Activity, title, $"report-{made[0].Id:N}-{reader.Id:N}")
            {
                Intro = made[0].Summary ?? First,
                Items = [.. changes.Where(c => c.Summary.Length > 0).Select(c => new EmailItem(c.Summary))],
                Action = new EmailAction("Open the report", app.Value.BuildUrl($"/w/{workspace.Slug}/d/{document.Id}?{Query(made[0])}"))
            }, cancellationToken);
    }

    private static string Query(DocumentVersionInfo report) => $"panel=history&version={report.Id}";
}
