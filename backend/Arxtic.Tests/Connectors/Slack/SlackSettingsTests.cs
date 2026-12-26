using Arxtic.Application.Sources.Hooks;
using Arxtic.Infrastructure.Connectors.Slack;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Connectors.Slack;

/// <summary>A Slack source's settings (CONTRACTS C38.2), and mrkdwn as Markdown.</summary>
public class SlackSettingsTests
{
    [Theory]
    [InlineData("""{"channel":"C0123ABCD"}""", "C0123ABCD", null)]
    [InlineData("""{"channel":"G0123ABCD"}""", "G0123ABCD", null)]
    [InlineData("""{"channel":" C0123ABCD "}""", "C0123ABCD", null)]
    [InlineData("""{"channel":"https://acme.slack.com/archives/C0123ABCD"}""", "C0123ABCD", null)]
    [InlineData("""{"channel":"https://acme.slack.com/archives/C0123ABCD/p1767304800000600"}""", "C0123ABCD", null)]
    [InlineData("""{"channel":"#launch-week_2"}""", null, "launch-week_2")]
    public void AChannel_IsAnId_ALink_OrAName(string config, string? id, string? name)
    {
        var settings = SlackSourceSettings.Parse(config).Settings!;

        (settings.ChannelId, settings.ChannelName).Should().Be((id, name));
        (settings.WindowDays, settings.MaxMessages, settings.IncludeThreads, settings.IncludeBots).Should().Be((7, 200, false, false));
    }

    [Fact]
    public void EverySetting_Parses()
    {
        SlackSourceSettings.Parse("""{"channel":"C0123ABCD","windowDays":30,"maxMessages":1000,"includeThreads":true,"includeBots":true}""")
            .Settings.Should().Be(new SlackSourceSettings("C0123ABCD", null, 30, 1000, true, true));
    }

    [Theory]
    [InlineData(null, "Give the Slack channel to read.")]
    [InlineData("[]", "Slack settings are a JSON object.")]
    [InlineData("{", "Slack settings aren't valid JSON.")]
    [InlineData("{}", "Give the Slack channel to read: its ID, its link, or #name.")]
    [InlineData("""{"channel":""}""", "Give the Slack channel to read: its ID, its link, or #name.")]
    [InlineData("""{"channel":"general"}""", "channel is a Slack channel's ID (C0123ABCD), its link, or #name in lower case.")]
    [InlineData("""{"channel":"#General"}""", "channel is a Slack channel's ID (C0123ABCD), its link, or #name in lower case.")]
    [InlineData("""{"channel":"D0123ABCD"}""", "channel is a Slack channel's ID (C0123ABCD), its link, or #name in lower case.")]
    [InlineData("""{"channel":"http://acme.slack.com/archives/C0123ABCD"}""", "channel is a Slack channel's ID (C0123ABCD), its link, or #name in lower case.")]
    [InlineData("""{"channel":"C0123ABCD","token":"xoxb-1"}""", "Slack settings have no \"token\" setting.")]
    [InlineData("""{"channel":"C0123ABCD","windowDays":0}""", "windowDays is a whole number from 1 to 30.")]
    [InlineData("""{"channel":"C0123ABCD","windowDays":31}""", "windowDays is a whole number from 1 to 30.")]
    [InlineData("""{"channel":"C0123ABCD","maxMessages":1001}""", "maxMessages is a whole number from 1 to 1000.")]
    [InlineData("""{"channel":"C0123ABCD","maxMessages":"5"}""", "maxMessages is a whole number from 1 to 1000.")]
    [InlineData("""{"channel":"C0123ABCD","includeThreads":"yes"}""", "includeThreads is true or false.")]
    [InlineData("""{"channel":"C0123ABCD","includeBots":1}""", "includeBots is true or false.")]
    public void BadSettings_SayWhatsWrong(string? config, string error)
    {
        SlackSourceSettings.Parse(config).Should().Be(((SlackSourceSettings?)null, error));
    }

    [Theory]
    [InlineData("slack:C0STUB0001:1767304800.000600", "C0STUB0001")]
    [InlineData("slack:C0STUB0001:", "C0STUB0001")]
    [InlineData("slack:nope:1", null)]
    [InlineData("drive:1", null)]
    [InlineData(null, null)]
    public void ANamesChannel_IsTheOneItsLastCheckResolved(string? validator, string? channel)
    {
        SlackSourceSettings.Parse("""{"channel":"#launch"}""").Settings!.ResolvedChannel(validator).Should().Be(channel);
        SlackSourceSettings.Parse("""{"channel":"C0123ABCD"}""").Settings!.ResolvedChannel(validator).Should().Be("C0123ABCD");
    }

    [Theory]
    [InlineData("*bold* and _italic_ and ~struck~", "**bold** and *italic* and ~~struck~~")]
    [InlineData("a*b*c and snake_case_name and 2*3*4", "a*b*c and snake_case_name and 2*3*4")]
    [InlineData("`*not bold*` and ```\n*block* <@U1>\n```", "`*not bold*` and ```\n*block* <@U1>\n```")]
    [InlineData("<https://example.org/a?b=1&amp;c=2|the *plan*>", "[the *plan*](https://example.org/a?b=1&c=2)")]
    [InlineData("<https://example.org>", "<https://example.org>")]
    [InlineData("<javascript:alert(1)|click>", "click")]
    [InlineData("<mailto:team@example.org|team@example.org>", "[team@example.org](mailto:team@example.org)")]
    [InlineData("hi <@U0ADA00001> and <@U0NOBODY0|someone>", "hi @Ada and @someone")]
    [InlineData("<@U0NOBODY0|someone@example.org>", "@U0NOBODY0")]
    [InlineData("in <#C0123ABCD|launch> and <#C0999>", "in #launch and #C0999")]
    [InlineData("<!here> <!channel> <!everyone> <!subteam^S123|@leads> <!date^1392734382^{date}|Feb 18>", "@here @channel @everyone @leads Feb 18")]
    [InlineData("a &lt;b&gt; &amp; c", "a <b> & c")]
    [InlineData("0 x", "0 x")]
    public void Mrkdwn_BecomesMarkdown(string mrkdwn, string markdown)
    {
        SlackMarkdown.ToMarkdown(mrkdwn, id => id == "U0ADA00001" ? "Ada" : null).Should().Be(markdown);
    }

    [Fact]
    public void PlainText_KeepsOnlyTheWords()
    {
        SlackMarkdown.ToPlainText("*Bold* <https://example.org|the plan> `code` <@U0ADA00001> ~old~ &amp;", id => "Ada")
            .Should().Be("Bold the plan code @Ada old &");
    }

    [Fact]
    public void Mentions_AreFound()
    {
        SlackMarkdown.Mentions("<@U1> and <@U2|two> but not <#C1|c> or <!here>").Should().Equal("U1", "U2");
    }
}
