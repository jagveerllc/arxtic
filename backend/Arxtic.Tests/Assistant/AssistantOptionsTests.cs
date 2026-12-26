using Arxtic.Application.Assistant;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Assistant;

public sealed class AssistantOptionsTests
{
    [Fact]
    public void TheDefaults_AreC29s_AndValid()
    {
        var options = new AssistantOptions();
        (options.Enabled, options.MaxSteps, options.MaxModelCalls, options.MaxPromptTokens, options.RequestsPerHour,
                options.MaxModelCallsPerWorkspacePerDay, options.MaxConcurrentRuns, options.SourceTokenBudget)
            .Should().Be((true, 6, 8, 60_000, 30, 500, 4, 6000));
        new AssistantOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(nameof(AssistantOptions.MaxSteps), 21)]
    [InlineData(nameof(AssistantOptions.MaxModelCalls), 0)]
    [InlineData(nameof(AssistantOptions.MaxPromptTokens), 100)]
    [InlineData(nameof(AssistantOptions.RequestsPerHour), 0)]
    [InlineData(nameof(AssistantOptions.MaxModelCallsPerWorkspacePerDay), -1)]
    [InlineData(nameof(AssistantOptions.MaxConcurrentRuns), 65)]
    [InlineData(nameof(AssistantOptions.SourceTokenBudget), 100)]
    public void AnOutOfRangeValue_FailsStartup(string setting, int value)
    {
        var options = new AssistantOptions();
        typeof(AssistantOptions).GetProperty(setting)!.SetValue(options, value);

        var result = new AssistantOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain($"Assistant:{setting}");
    }

    [Theory]
    [InlineData("Write a competitor brief about Acme", "Write a competitor brief about Acme")]
    [InlineData("\n\n# Acme plans\nmore", "Acme plans")]
    [InlineData("", "Draft")]
    public void ADraftsFirstTitle_IsThePromptsFirstLine(string prompt, string title) =>
        AssistantRunner.DraftTitle(prompt).Should().Be(title);

    [Fact]
    public void ALongTitle_IsCutAtAWord() =>
        AssistantRunner.DraftTitle(string.Join(' ', Enumerable.Repeat("word", 40))).Should().HaveLength(80).And.EndWith("word…");

    [Fact]
    public async Task AReservation_WaitsForTheLastRequestToLetGo_ButNotForever_AndAFullQueueSaysSo()
    {
        var queue = new AssistantQueue(null!, Options.Create(new AssistantOptions { MaxConcurrentRuns = 1 }), TimeProvider.System,
            NullLogger<AssistantQueue>.Instance);
        var user = Guid.NewGuid();
        queue.TryReserve(user).Should().BeTrue();

        // The last request saved itself as finished and lets go of its place a moment later.
        _ = Task.Delay(100).ContinueWith(_ => queue.Unreserve(user));
        (await queue.ReserveAsync(user, default)).Should().Be(AssistantQueue.Reservation.Held);

        var waited = System.Diagnostics.Stopwatch.StartNew();
        (await queue.ReserveAsync(user, default)).Should().Be(AssistantQueue.Reservation.UserBusy);
        waited.Elapsed.Should().BeGreaterThanOrEqualTo(AssistantQueue.ReserveWait - TimeSpan.FromMilliseconds(100));

        for (var i = 0; i < queue.Capacity - 1; i++)
            queue.TryReserve(Guid.NewGuid()).Should().BeTrue();
        (await queue.ReserveAsync(Guid.NewGuid(), default)).Should().Be(AssistantQueue.Reservation.Full);
    }
}
