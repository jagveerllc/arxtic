using Arxtic.Application.Documents.Collab;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Collab;

/// <summary>How a refusal of the collab service becomes a problem for the client.</summary>
public class CollabRejectionTests
{
    [Theory]
    [InlineData(CollabErrorKind.InvalidRequest, 422, "invalid-content")]
    [InlineData(CollabErrorKind.Conflict, 409, "document-conflict")]
    [InlineData(CollabErrorKind.NotFound, 404, "content-not-found")]
    [InlineData(CollabErrorKind.AlreadyApplied, 409, "document-conflict")]
    [InlineData(CollabErrorKind.TooLargeToConvert, 413, "too-large-to-convert")]
    [InlineData(CollabErrorKind.SectionNotFound, 404, "section-not-found")]
    public void EachKind_HasAStatusAndType(CollabErrorKind kind, int status, string type)
    {
        var problem = new CollabRequestException(kind, 400, "reason").ToProblem();

        problem.Status.Should().Be(status);
        problem.Code.Should().Be(type);
    }

    [Fact]
    public void InvalidContent_PassesOnTheReason_Shortened()
    {
        var problem = new CollabRequestException(CollabErrorKind.InvalidRequest, 422, new string('x', 1000)).ToProblem();

        problem.Message.Should().StartWith("The content couldn't be used: xxx");
        problem.Message.Length.Should().BeLessThan(CollabRejectedException.MaxReasonLength + 50);
    }

    [Fact]
    public void TooLargeToConvert_SaysSo_AndPassesOnTheMax()
    {
        var withMax = new CollabRequestException(CollabErrorKind.TooLargeToConvert, 413, "More than 20000 blocks.", 20000).ToProblem();
        var withoutMax = new CollabRequestException(CollabErrorKind.TooLargeToConvert, 413, "Out of memory").ToProblem();

        withMax.Message.Should().Contain("too big to convert");
        withMax.Extensions.Should().ContainKey("max").WhoseValue.Should().Be(20000L);
        withoutMax.Extensions.Should().NotContainKey("max");
    }

    [Fact]
    public void OtherKinds_DontPassOnTheCollabServicesDetail()
    {
        new CollabRequestException(CollabErrorKind.Conflict, 409, "internal state xyz").ToProblem().Message.Should().NotContain("xyz");
        new CollabRequestException(CollabErrorKind.NotFound, 404, "internal state xyz").ToProblem().Message.Should().NotContain("xyz");
        new CollabRequestException(CollabErrorKind.SectionNotFound, 404, "internal state xyz").ToProblem().Message.Should().NotContain("xyz");
    }
}
