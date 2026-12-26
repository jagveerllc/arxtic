using Arxtic.Application.Sources;
using Arxtic.Domain.Sources;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Sources;

/// <summary>Sources:* settings: the defaults start, values bind, and invalid values stop startup.</summary>
public class SourcesStartupTests
{
    [Fact]
    public void Defaults_Start()
    {
        using var factory = new ArxticApiFactory();
        factory.CreateClient();

        var options = factory.Services.GetRequiredService<IOptions<SourcesOptions>>().Value;

        options.MinCheckInterval.Should().Be(CheckInterval.Every15Minutes);
        options.SnapshotRetentionDays.Should().Be(90);
        options.WebPage.MaxBytes.Should().Be(2 * 1024 * 1024);
        options.WebPage.UserAgent.Should().Be(SourcesOptions.DefaultUserAgent);
        options.WebPage.MaxDepth.Should().Be(512);
        options.WebPage.MaxElements.Should().Be(100_000);
        options.WebPage.ExtractTimeout.Should().Be(TimeSpan.FromSeconds(15));
        options.SnapshotMaxPerSource.Should().Be(200);
        options.WebPage.MaxParseAllocationBytes.Should().BeNull();
        options.WebPage.EffectiveMaxParseAllocationBytes.Should().Be(80L * 1024 * 1024, "40 times the 2 MiB MaxBytes");
        options.WebPage.MaxConcurrentExtractions.Should().Be(1);
        factory.Services.GetRequiredService<Arxtic.Infrastructure.Connectors.WebPageExtractionGate>().Slots.CurrentCount.Should().Be(1);
        factory.Services.CreateScope().ServiceProvider.GetRequiredService<ISourceChecker>().Should().BeOfType<SourceChecker>();
    }

    [Fact]
    public void Settings_Bind()
    {
        using var factory = new ArxticApiFactory(new Dictionary<string, string?>
        {
            ["Sources:MinCheckInterval"] = "hourly",
            ["Sources:SnapshotRetentionDays"] = "30",
            ["Sources:WebPage:UserAgent"] = "ExampleBot/1.0",
            ["Sources:WebPage:MaxBytes"] = "4194304",
            ["Sources:WebPage:MaxDepth"] = "256",
            ["Sources:WebPage:MaxElements"] = "50000",
            ["Sources:WebPage:ExtractTimeout"] = "00:00:30",
            ["Sources:SnapshotMaxPerSource"] = "500",
            ["Sources:WebPage:MaxParseAllocationBytes"] = "104857600",
            ["Sources:WebPage:MaxConcurrentExtractions"] = "2"
        });
        factory.CreateClient();

        var options = factory.Services.GetRequiredService<IOptions<SourcesOptions>>().Value;

        options.MinCheckInterval.Should().Be(CheckInterval.Hourly);
        options.SnapshotRetentionDays.Should().Be(30);
        options.WebPage.UserAgent.Should().Be("ExampleBot/1.0");
        options.WebPage.MaxBytes.Should().Be(4194304);
        options.WebPage.MaxDepth.Should().Be(256);
        options.WebPage.MaxElements.Should().Be(50_000);
        options.WebPage.ExtractTimeout.Should().Be(TimeSpan.FromSeconds(30));
        options.SnapshotMaxPerSource.Should().Be(500);
        options.WebPage.MaxParseAllocationBytes.Should().Be(100L * 1024 * 1024);
        options.WebPage.EffectiveMaxParseAllocationBytes.Should().Be(100L * 1024 * 1024, "an explicit budget wins");
        options.WebPage.MaxConcurrentExtractions.Should().Be(2);
    }

    [Theory]
    [InlineData("Sources:MinCheckInterval", "Manual", "Sources:MinCheckInterval")]
    [InlineData("Sources:MinCheckInterval", "Fortnightly", "Fortnightly")]
    [InlineData("Sources:SnapshotRetentionDays", "0", "Sources:SnapshotRetentionDays")]
    [InlineData("Sources:WebPage:MaxBytes", "100", "Sources:WebPage:MaxBytes")]
    [InlineData("Sources:WebPage:MaxDepth", "10", "Sources:WebPage:MaxDepth")]
    [InlineData("Sources:WebPage:MaxElements", "5000000", "Sources:WebPage:MaxElements")]
    [InlineData("Sources:WebPage:ExtractTimeout", "00:10:00", "Sources:WebPage:ExtractTimeout")]
    [InlineData("Sources:SnapshotMaxPerSource", "5", "Sources:SnapshotMaxPerSource")]
    [InlineData("Sources:WebPage:MaxParseAllocationBytes", "1000", "Sources:WebPage:MaxParseAllocationBytes")]
    [InlineData("Sources:WebPage:MaxConcurrentExtractions", "0", "Sources:WebPage:MaxConcurrentExtractions")]
    [InlineData("App:PreviousSigningSecrets:0", "too-short", "App:PreviousSigningSecrets")]
    [InlineData("Sources:InboundEmail:Format", "mime", "Sources:InboundEmail:AddressTemplate is required")]
    [InlineData("Sources:InboundEmail:Format", "smtp", "Sources:InboundEmail:Format must be")]
    [InlineData("Sources:InboundEmail:MaxMessageBytes", "1024", "Sources:InboundEmail:MaxMessageBytes")]
    public void InvalidValues_StopStartup(string key, string value, string message)
    {
        using var factory = new ArxticApiFactory(new Dictionary<string, string?> { [key] = value });

        var act = () => factory.CreateClient();

        act.Should().Throw<Exception>().Which.ToString().Should().Contain(message);
    }

    [Theory]
    [InlineData(1 * 1024 * 1024, 40L * 1024 * 1024)]
    [InlineData(4 * 1024 * 1024, 160L * 1024 * 1024)]
    [InlineData(32 * 1024 * 1024, 256L * 1024 * 1024)]
    public void TheDefaultParseBudget_Follows_MaxBytes_UpTo256MiB(int maxBytes, long budget)
    {
        new WebPageSourceOptions { MaxBytes = maxBytes }.EffectiveMaxParseAllocationBytes.Should().Be(budget);
    }
}
