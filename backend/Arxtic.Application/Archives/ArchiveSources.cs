using System.Text.Json;
using Arxtic.Application.Authorization;
using Arxtic.Application.Connectors;
using Arxtic.Application.Documents;
using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.Credentials;
using Arxtic.Domain.Projects;
using Arxtic.Domain.Sources;
using FluentValidation;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime;
using MediatR;

namespace Arxtic.Application.Archives;

/// <summary>Brings back the sources an archive's live sections read (CONTRACTS C48.3), where that is safe.</summary>
public sealed class ArchiveSources(
    ISourceRepository sources, IMediator mediator, IConnectorFactory connectors, IProjectAccountRepository accounts, AppSecret app)
{
    /// <summary>
    /// Recreates the manifest's sources the import's live sections read (and, from a one-project archive, that project's
    /// other sources) in the project, where it is safe: a connector this server offers, with no secret left out of
    /// the archive, that needs no account the project hasn't connected, and whose content is in its settings. A source
    /// of the project with the same connector and the same name or settings is used instead of a new one.
    /// </summary>
    internal async Task<SourceMap> RecreateAsync(
        WorkspaceCaller caller, Project project, ArchiveManifest? manifest, Dictionary<string, ManifestDocument> described,
        IReadOnlyList<string> documentPaths, Dictionary<Guid, Guid> sectionIds, ReportBuilder report, CancellationToken cancellationToken)
    {
        var map = new SourceMap();
        if (manifest is null || manifest.Sources.Count == 0)
            return map;
        var read = documentPaths.Where(described.ContainsKey)
            .SelectMany(p => described[p].LiveSections)
            .Where(s => sectionIds.ContainsKey(s.Id))
            .SelectMany(s => s.Inputs)
            .Where(i => i.SourceId is not null)
            .Select(i => i.SourceId!.Value)
            .ToHashSet();
        var single = manifest.Projects.Count == 1 ? manifest.Projects[0].Id : (Guid?)null;
        var wanted = manifest.Sources.Where(s => read.Contains(s.Id) || s.ProjectId == single).DistinctBy(s => s.Id).ToList();
        if (wanted.Count == 0)
            return map;

        var existing = (await sources.ListByProjectAsync(project.Id, cancellationToken)).ToList();
        foreach (var source in wanted)
        {
            var name = TextCut.Prefix((source.Name ?? string.Empty).Trim(), 200);
            if (!Enum.TryParse<ConnectorType>(source.Connector, ignoreCase: true, out var connector) || !Enum.IsDefined(connector) || name.Length == 0)
            {
                if (read.Contains(source.Id))
                    report.Skip(source.Name ?? "source", "This source's connector isn't known here.");
                continue;
            }
            if (existing.FirstOrDefault(s => s.ConnectorType == connector && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) is { } same)
            {
                map.Map[source.Id] = same.Id;
                continue;
            }
            var unsafeReason = await UnsafeReasonAsync(project, connector, source, cancellationToken);
            if (unsafeReason is not null)
            {
                report.Skip(name, $"The source wasn't recreated: {unsafeReason}");
                continue;
            }
            var config = source.Config is { ValueKind: JsonValueKind.Object } settings ? settings.GetRawText()
                : source.Config is { ValueKind: JsonValueKind.String } raw ? raw.GetString() : null;
            if (SameSource.Find(app, existing, connector, config) is { } reads)
            {
                map.Map[source.Id] = reads.Id;
                continue;
            }
            var interval = ArchiveManifest.Parse(source.CheckInterval, CheckInterval.Daily);
            try
            {
                Source made;
                try
                {
                    made = await mediator.Send(new CreateSourceCommand(project.Id, connector, name, config, caller.User.Sub, interval), cancellationToken);
                }
                catch (ProblemException) when (interval != CheckInterval.Daily)
                {
                    // An interval this workspace's plan doesn't allow: the default instead.
                    made = await mediator.Send(new CreateSourceCommand(project.Id, connector, name, config, caller.User.Sub), cancellationToken);
                }
                map.Map[source.Id] = made.Id;
                map.Created++;
                existing.Add(made);
            }
            catch (Exception ex) when (ex is ProblemException or ValidationException)
            {
                report.Skip(name, $"The source wasn't recreated: {TextCut.Prefix(ex.Message, 200)}");
            }
        }
        return map;
    }

    private async Task<string?> UnsafeReasonAsync(Project project, ConnectorType connector, ManifestSource source, CancellationToken cancellationToken)
    {
        if (connector.HoldsItsContent())
            return "its content isn't in the archive.";
        if (source.SecretsLeftOut)
            return "its settings held a secret, which an archive leaves out. Add it again with its secret.";
        if (!connectors.Supports(connector))
            return "this server doesn't offer its connector.";
        ConnectorDescriptor descriptor;
        try
        {
            descriptor = connectors.GetConnector(connector).Describe();
        }
        catch (NotSupportedException)
        {
            return "this server doesn't offer its connector.";
        }
        if (!descriptor.Available)
            return $"{descriptor.Label} sources aren't set up on this server.";
        if (descriptor.Credential == CredentialNeed.Required)
        {
            if (!ConnectorProviders.TryParse(descriptor.CredentialProvider, out var provider) ||
                await accounts.FindAsync(project.Id, provider, cancellationToken) is not { RefusedAt: null })
                return $"it reads through an account: connect {(ConnectorProviders.TryParse(descriptor.CredentialProvider, out var p) ? ConnectorProviders.NameOf(p) : descriptor.Label)} in the project's sources, then add it.";
        }
        return null;
    }
}
