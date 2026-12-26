using System.Globalization;
using Arxtic.Application.LiveSections.Commands;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using MediatR;

namespace Arxtic.Application.Documents.Reports;

/// <summary><c>time</c> is <c>HH:mm</c> in <c>timezone</c>.</summary>
public sealed record WeeklyReportView(DayOfWeek Weekday, string Time, string Timezone, IReadOnlyList<Guid> Readers, DateTime NextAt)
{
    public static WeeklyReportView From(WeeklyReport report) => new(
        report.Weekday, report.Time.ToString("HH:mm", CultureInfo.InvariantCulture), report.TimeZone, report.ReaderUserIds, report.NextAt);
}

/// <param name="People">The members who can open the document, by name: who can be sent it.</param>
/// <param name="You">Who asks, one of them.</param>
/// <param name="LastReportAt">When its latest report was made.</param>
public sealed record WeeklyReportDetailView(WeeklyReportView? Report, IReadOnlyList<UserRef> People, Guid You, DateTime? LastReportAt);

/// <summary>A document's weekly report (CONTRACTS C12.4), for members who can edit the document.</summary>
public sealed record GetWeeklyReportQuery(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest<WeeklyReportDetailView>;

public sealed class GetWeeklyReportQueryHandler(
    IDocumentAccessResolver documentAccess, IWeeklyReportRepository reports, IDocumentVersionRepository versions, IUserRepository users, ReportReaders readers)
    : IRequestHandler<GetWeeklyReportQuery, WeeklyReportDetailView>
{
    public async Task<WeeklyReportDetailView> Handle(GetWeeklyReportQuery request, CancellationToken cancellationToken)
    {
        var (_, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        return new WeeklyReportDetailView(
            await reports.GetAsync(document.Id, cancellationToken) is { } report ? WeeklyReportView.From(report) : null,
            await readers.PossibleAsync(document, cancellationToken),
            (await users.GetBySubAsync(request.Sub, cancellationToken))!.Id,
            (await versions.ListReportsAsync(document.Id, 1, cancellationToken)).FirstOrDefault()?.CreatedAt);
    }
}

/// <summary>
/// Sets when a document's weekly report is made and who is sent it: members who can open the document.
/// </summary>
public sealed record SetWeeklyReportCommand(
    string Sub, string WorkspaceSlug, Guid DocumentId, DayOfWeek Weekday, string Time, string Timezone, IReadOnlyList<Guid> Readers)
    : IRequest<WeeklyReportView>;

public sealed class SetWeeklyReportCommandValidator : AbstractValidator<SetWeeklyReportCommand>
{
    public SetWeeklyReportCommandValidator()
    {
        RuleFor(x => x.Time).NotEmpty();
        RuleFor(x => x.Timezone).NotEmpty();
        RuleFor(x => x.Readers).NotEmpty().WithMessage("Choose who gets the report.");
        RuleFor(x => x.Readers.Count).LessThanOrEqualTo(WeeklyReport.MaxReaders).When(x => x.Readers is not null)
            .WithName("readers").WithMessage($"A report goes to at most {WeeklyReport.MaxReaders} people.");
    }
}

public sealed class SetWeeklyReportCommandHandler(
    IDocumentAccessResolver documentAccess, IWeeklyReportRepository reports, ReportReaders readers, TimeProvider time)
    : IRequestHandler<SetWeeklyReportCommand, WeeklyReportView>
{
    public async Task<WeeklyReportView> Handle(SetWeeklyReportCommand request, CancellationToken cancellationToken)
    {
        var (_, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        var rhythm = new RhythmRequest(RhythmKind.Weekly, request.Time, request.Weekday, request.Timezone).ToRhythm();
        var people = await readers.PossibleAsync(document, cancellationToken);
        if (request.Readers.Except(people.Select(p => p.Id)).Any())
            throw new RuleException(400, "A report goes to members who can open the document.");

        if (await reports.GetAsync(document.Id, cancellationToken) is not { } report)
            reports.Add(report = new WeeklyReport(document.Id));
        report.Set(rhythm, request.Readers, time.GetUtcNow().UtcDateTime);
        await reports.SaveChangesAsync(cancellationToken);
        return WeeklyReportView.From(report);
    }
}

/// <summary>Stops a document's weekly report. The reports it made stay in the history.</summary>
public sealed record StopWeeklyReportCommand(string Sub, string WorkspaceSlug, Guid DocumentId) : IRequest;

public sealed class StopWeeklyReportCommandHandler(IDocumentAccessResolver documentAccess, IWeeklyReportRepository reports)
    : IRequestHandler<StopWeeklyReportCommand>
{
    public async Task Handle(StopWeeklyReportCommand request, CancellationToken cancellationToken)
    {
        var (_, document) = await DocumentAccess.RequireAsync(
            documentAccess, request.Sub, request.WorkspaceSlug, request.DocumentId, WorkspacePermission.EditContent, cancellationToken);
        if (await reports.GetAsync(document.Id, cancellationToken) is not { } report)
            return;
        reports.Remove(report);
        await reports.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Who a document's report can go to.</summary>
public sealed class ReportReaders(IWorkspaceRepository workspaces, IUserRepository users, DocumentShareGrants shares)
{
    /// <summary>The members who can open the document, by name.</summary>
    public async Task<IReadOnlyList<UserRef>> PossibleAsync(Document document, CancellationToken cancellationToken)
    {
        var grants = await shares.ByPersonAsync(document.Id, cancellationToken);
        var ids = (await workspaces.ListMembersAsync(document.WorkspaceId, cancellationToken))
            .Where(m => DocumentAccess.Effective(m.Role, document.Restricted, grants.GetValueOrDefault(m.UserId)) is not null)
            .Select(m => m.UserId).ToList();
        return (await users.GetByIdsAsync(ids, cancellationToken)).Select(UserRef.From).OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
