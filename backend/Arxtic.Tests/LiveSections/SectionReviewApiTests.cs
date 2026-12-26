using System.Net;
using System.Net.Http.Json;
using Arxtic.Domain.Pipeline;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// A person changing a section's settings, or resuming it, reviewed it: its deletion ledger starts again (CONTRACTS
/// C25.3). A refused change isn't a review.
/// </summary>
public sealed class SectionReviewApiTests : IAsyncLifetime
{
    private LiveSectionsApiHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = new LiveSectionsApiHarness();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task ASettingsChangeOrAResume_ResetsTheDeletionLedger_ARefusedOneDoesnt()
    {
        var document = await _h.CreateDocumentAsync();
        var section = (await _h.CreateSectionAsync(document, new { title = "Pricing", placement = new { wrapBlocks = _h.Collab.BlockIds(document) } }))
            .GetProperty("id").GetGuid();
        var member = _h.As(_h.Member);
        Ledger(section);

        (await _h.As(_h.Viewer).PutAsJsonAsync(_h.Url($"sections/{section}"), new { title = "Mine" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _h.Ledgers.Ledgers.Should().ContainKey(section, "a viewer's refused change reviewed nothing");

        (await member.PutAsJsonAsync(_h.Url($"sections/{section}"), new { instruction = "Keep the prices current." })).EnsureSuccessStatusCode();
        _h.Ledgers.Ledgers.Should().NotContainKey(section, "a settings change is a review");

        (await member.PutAsJsonAsync(_h.Url($"sections/{section}"), new { status = "Paused" })).EnsureSuccessStatusCode();
        Ledger(section);
        (await member.PutAsJsonAsync(_h.Url($"sections/{section}"), new { status = "Active" })).EnsureSuccessStatusCode();
        _h.Ledgers.Ledgers.Should().NotContainKey(section, "so is a resume");
    }

    private void Ledger(Guid section) => _h.Ledgers.Ledgers[section] = new SectionDeletionLedger(section, 100, 30, DateTime.UtcNow);
}
