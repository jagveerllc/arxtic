using Arxtic.Infrastructure.Pipeline;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Pipeline;

/// <summary>The in-memory generation limit counts per person and target per UTC day and keeps only today's counts.</summary>
public class RateLimitServiceTests
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 16, 23, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task FiftyGenerations_ADay_ThenRefused_UntilTheNextUtcDay()
    {
        var limit = new RateLimitService(NullLogger<RateLimitService>.Instance, _time);
        var user = Guid.NewGuid();
        var target = Guid.NewGuid();

        for (var i = 0; i < 50; i++)
            await limit.IncrementAsync(user, target);
        (await limit.CanGenerateAsync(user, target)).Should().BeFalse();
        (await limit.CanGenerateAsync(Guid.NewGuid(), target)).Should().BeTrue("someone else has their own count");
        (await limit.CanGenerateAsync(null, target)).Should().BeTrue("scheduled runs count apart from people");

        _time.Advance(TimeSpan.FromHours(1));

        (await limit.CanGenerateAsync(user, target)).Should().BeTrue();
        limit.Count(user, target).Should().Be(0);
    }

    [Fact]
    public async Task ANewDay_DropsThePreviousDaysCounts()
    {
        var limit = new RateLimitService(NullLogger<RateLimitService>.Instance, _time);
        for (var i = 0; i < 20; i++)
            await limit.IncrementAsync(Guid.NewGuid(), Guid.NewGuid());
        limit.Tracked.Should().Be(20);

        _time.Advance(TimeSpan.FromDays(1));
        await limit.IncrementAsync(null, Guid.NewGuid());

        limit.Tracked.Should().Be(1);
    }
}
