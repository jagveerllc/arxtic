using Arxtic.Domain.Documents;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.Documents;

public class DocumentTests
{
    private static readonly Guid Workspace = Guid.NewGuid();
    private static readonly Guid Project = Guid.NewGuid();
    private static readonly Guid User = Guid.NewGuid();

    [Fact]
    public void New_IsCreatedAndEditedByItsCreator()
    {
        var document = new Document(Workspace, Project, "  Brief  ", User, "battlecard");

        document.Id.Should().NotBeEmpty();
        document.Title.Should().Be("Brief");
        document.WorkspaceId.Should().Be(Workspace);
        document.ProjectId.Should().Be(Project);
        document.CreatedByUserId.Should().Be(User);
        document.LastEditedByUserId.Should().Be(User);
        document.LastEditedAt.Should().Be(document.CreatedAt);
        document.TemplateKey.Should().Be("battlecard");
        document.IsTrashed.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Title_IsRequired(string title)
    {
        var act = () => new Document(Workspace, Project, title, User);

        act.Should().Throw<RuleException>();
    }

    [Fact]
    public void Title_HasAMaximumLength()
    {
        var document = new Document(Workspace, Project, "Brief", User);

        document.Invoking(d => d.Rename(new string('t', Document.MaxTitleLength + 1))).Should().Throw<RuleException>();
        document.Rename(new string('t', Document.MaxTitleLength));
        document.Title.Should().HaveLength(Document.MaxTitleLength);
    }

    [Fact]
    public void Brief_IsTrimmed_AndBlankClearsIt()
    {
        var document = new Document(Workspace, Project, "Brief", User);

        document.SetBrief("  For sales  ");
        document.Brief.Should().Be("For sales");
        document.SetBrief(" ");
        document.Brief.Should().BeNull();
        document.Invoking(d => d.SetBrief(new string('b', Document.MaxBriefLength + 1))).Should().Throw<RuleException>();
    }

    [Fact]
    public void Trash_AndRestore()
    {
        var document = new Document(Workspace, Project, "Brief", User);

        document.MoveToTrash(DateTime.UtcNow);
        document.IsTrashed.Should().BeTrue();
        var deletedAt = document.DeletedAt;
        document.MoveToTrash(DateTime.UtcNow);
        document.DeletedAt.Should().Be(deletedAt, "trashing twice keeps the first time");

        document.RestoreFromTrash(DateTime.UtcNow);
        document.IsTrashed.Should().BeFalse();
        document.DeletedAt.Should().BeNull();
    }

    [Fact]
    public void Ids_AreRequired()
    {
        FluentActions.Invoking(() => new Document(Guid.Empty, Project, "T", User)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new Document(Workspace, Guid.Empty, "T", User)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new Document(Workspace, Project, "T", Guid.Empty)).Should().Throw<ArgumentException>();
        new Document(Workspace, Project, "T", User).Invoking(d => d.MoveTo(Guid.Empty)).Should().Throw<ArgumentException>();
    }
}
