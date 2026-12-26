using Arxtic.Application.Authorization;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Application.Sources;
using Arxtic.Application.Sources.Commands;
using Arxtic.Application.Sources.Queries;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Authorization;

public class ProjectAuthorizationTests
{
    [Fact]
    public async Task CreateSource_WithoutProjectAccess_ThrowsNotFound()
    {
        var users = new InMemoryUserRepository(new User("user|caller", "Caller", "caller@example.com"));
        var sources = new MemorySourceRepository();
        var handler = new CreateSourceCommandHandler(
            sources, new FakeConnectorFactory(), users, FakeAccessControl.Deny(), TestCredentials.App(), TestStorage.Of(sources), TimeProvider.System,
            Options.Create(new SourcesOptions()), NullLogger<CreateSourceCommandHandler>.Instance);

        var act = () => handler.Handle(
            new CreateSourceCommand(Guid.NewGuid(), ConnectorType.Manual, "Notes", null, "user|caller"),
            CancellationToken.None);

        await act.Should().ThrowAsync<RuleException>();
        sources.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSource_WhenProjectDoesNotMatch_ThrowsNotFound()
    {
        var projectId = Guid.NewGuid();
        var otherProject = Guid.NewGuid();
        var source = new Source(otherProject, ConnectorType.Api, "API", """{"url":"https://example.com"}""");
        var sources = new MemorySourceRepository(source);
        var handler = new GetSourceByIdQueryHandler(
            sources,
            new InMemorySourceSnapshotRepository(),
            new InMemoryLiveSectionRepository(),
            new InMemoryDocumentRepository(),
            new InMemoryUserRepository(new User("user|caller", "Caller", "caller@example.com")),
            new DocumentShareGrants(new InMemoryDocumentSharingRepository(), TimeProvider.System),
            FakeAccessControl.Allow());

        var act = () => handler.Handle(
            new GetSourceByIdQuery(projectId, source.Id, "user|caller"),
            CancellationToken.None);

        await act.Should().ThrowAsync<RuleException>();
    }

    private sealed class MemorySourceRepository : ISourceRepository
    {
        private readonly List<Source> _sources = [];
        public IReadOnlyList<Source> Saved => _sources;
        public MemorySourceRepository(params Source[] sources) => _sources.AddRange(sources);
        public Task<Source?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_sources.FirstOrDefault(s => s.Id == id));
        public Task<IReadOnlyList<Source>> ListByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<IReadOnlyList<Source>> ListByProjectAsync(Guid projectId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Source>>(_sources.Where(s => s.ProjectId == projectId).ToList());
        public Task<IReadOnlyList<Guid>> ListDueForCheckAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task AddAsync(Source source, CancellationToken cancellationToken = default)
        {
            _sources.Add(source);
            return Task.CompletedTask;
        }
        public Task DeleteAsync(Source source, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveChangesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
