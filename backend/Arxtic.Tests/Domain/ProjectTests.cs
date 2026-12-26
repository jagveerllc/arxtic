using Arxtic.Domain.Projects;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.Domain;

public class ProjectTests
{
    private static readonly Guid ValidWorkspaceId = Guid.NewGuid();
    private static readonly Guid ValidUserId = Guid.NewGuid();

    [Fact]
    public void Constructor_ValidInput_CreatesProject()
    {
        var project = new Project("My Project", ValidWorkspaceId, ValidUserId, "A description");

        project.Id.Should().NotBeEmpty();
        project.Name.Should().Be("My Project");
        project.WorkspaceId.Should().Be(ValidWorkspaceId);
        project.CreatedByUserId.Should().Be(ValidUserId);
        project.Description.Should().Be("A description");
        project.ArchivedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_EmptyName_Throws(string? name)
    {
        var act = () => new Project(name!, ValidWorkspaceId, ValidUserId);

        act.Should().Throw<RuleException>();
    }

    [Fact]
    public void Constructor_NameTooLong_Throws()
    {
        var act = () => new Project(new string('a', 201), ValidWorkspaceId, ValidUserId);

        act.Should().Throw<RuleException>();
    }

    [Fact]
    public void Constructor_EmptyWorkspaceId_Throws()
    {
        var act = () => new Project("Project", Guid.Empty, ValidUserId);

        act.Should().Throw<ArgumentException>().WithParameterName("workspaceId");
    }

    [Fact]
    public void Constructor_EmptyCreatorId_Throws()
    {
        var act = () => new Project("Project", ValidWorkspaceId, Guid.Empty);

        act.Should().Throw<ArgumentException>().WithParameterName("createdByUserId");
    }

    [Fact]
    public void Constructor_DescriptionTooLong_Throws()
    {
        var act = () => new Project("Project", ValidWorkspaceId, ValidUserId, new string('a', 2001));

        act.Should().Throw<RuleException>();
    }

    [Fact]
    public void Archive_SetsArchivedAt()
    {
        var project = new Project("Project", ValidWorkspaceId, ValidUserId);

        project.Archive();

        project.ArchivedAt.Should().NotBeNull();
        project.ArchivedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Unarchive_ClearsArchivedAt()
    {
        var project = new Project("Project", ValidWorkspaceId, ValidUserId);
        project.Archive();

        project.Unarchive();

        project.ArchivedAt.Should().BeNull();
    }

    [Fact]
    public void UpdateName_ValidName_Updates()
    {
        var project = new Project("Old", ValidWorkspaceId, ValidUserId);

        project.UpdateName("New");

        project.Name.Should().Be("New");
    }

    [Fact]
    public void UpdateDescription_ValidDescription_Updates()
    {
        var project = new Project("Project", ValidWorkspaceId, ValidUserId);

        project.UpdateDescription("New description");

        project.Description.Should().Be("New description");
    }

    [Fact]
    public void UpdateDescription_Null_ClearsDescription()
    {
        var project = new Project("Project", ValidWorkspaceId, ValidUserId, "Old");

        project.UpdateDescription(null);

        project.Description.Should().BeNull();
    }
}
