using System.Text.Json;
using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Infrastructure.Connectors;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Connectors;

/// <summary>Manual notes and uploaded documents: the text itself, or the upload, is the change signal.</summary>
public class LocalConnectorTests
{
    [Fact]
    public async Task Manual_ChangedWhenTheNoteIsEdited_UnchangedOtherwise_FailedWhenEmpty()
    {
        var check = new ConnectorCheck(new ManualConnector(NullLogger<ManualConnector>.Instance), ConnectorType.Manual, "Launch on Monday.");

        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged);

        check.Source.UpdateConnectionConfig("Launch on Tuesday.");
        var edited = await check.CheckAsync();
        edited.Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.DiffFromPrevious.Should().Contain("+Launch on Tuesday.");

        check.Source.UpdateConnectionConfig("   ");
        var empty = await check.CheckAsync();
        empty.Outcome.Should().Be(SourceCheckOutcome.Failed);
        empty.Error.Should().Be("The note is empty.");
    }

    [Fact]
    public async Task StaticDoc_IsUnchangedUntilANewUpload_AndFailsWithoutContent()
    {
        var check = new ConnectorCheck(new StaticDocConnector(NullLogger<StaticDocConnector>.Instance), ConnectorType.StaticDoc,
            Upload("Q3 report text", "2026-11-01T10:00:00.0000000Z"));

        var first = await check.CheckAsync();
        first.Outcome.Should().Be(SourceCheckOutcome.Changed);
        check.Latest.ETag.Should().Be("upload:2026-11-01T10:00:00.0000000Z");
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Unchanged);

        check.Source.UpdateConnectionConfig(Upload("Q3 report text, revised", "2026-11-02T10:00:00.0000000Z"));
        (await check.CheckAsync()).Outcome.Should().Be(SourceCheckOutcome.Changed);

        check.Source.UpdateConnectionConfig("""{"fileName":"empty.pdf"}""");
        var failed = await check.CheckAsync();
        failed.Outcome.Should().Be(SourceCheckOutcome.Failed);
        failed.Error.Should().Contain("no parsed content");
    }

    private static string Upload(string text, string uploadedAt) => JsonSerializer.Serialize(new
    {
        fileName = "report.txt",
        fileType = "txt",
        originalSizeBytes = text.Length,
        uploadedAtUtc = uploadedAt,
        parsedContent = text
    });
}
