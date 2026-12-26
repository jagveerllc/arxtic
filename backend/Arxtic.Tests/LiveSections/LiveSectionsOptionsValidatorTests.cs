using Arxtic.Application.LiveSections;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.LiveSections;

public class LiveSectionsOptionsValidatorTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(500, true)]
    [InlineData(LiveSectionsOptionsValidator.MaxModelCallsPerDayLimit, true)]
    [InlineData(-1, false)]
    [InlineData(LiveSectionsOptionsValidator.MaxModelCallsPerDayLimit + 1, false)]
    public void TheDailyModelCallCap_IsZeroForNone_OrAPositiveCount(int cap, bool valid)
    {
        var result = new LiveSectionsOptionsValidator().Validate(null, new LiveSectionsOptions { MaxModelCallsPerWorkspacePerDay = cap });

        result.Succeeded.Should().Be(valid);
        if (!valid)
            result.FailureMessage.Should().Contain("LiveSections:MaxModelCallsPerWorkspacePerDay must be 0 (no cap)");
    }

    [Fact]
    public void TheDefaultCap_Is500() => new LiveSectionsOptions().MaxModelCallsPerWorkspacePerDay.Should().Be(500);
}
