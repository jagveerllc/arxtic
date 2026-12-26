using Arxtic.Application.Connectors;
using Jagveer.Platform.Runtime.Outbound;
using Xunit;

namespace Arxtic.Tests.Connectors;

public sealed class SecretAddressTests
{
    [Theory]
    [InlineData("https://jira.example.org/base", null)]
    [InlineData("http://localhost:7880/jira", null)]
    [InlineData("http://jira.internal:8080", null)]
    [InlineData("http://jira.example.org", "must use https.")]
    [InlineData("https://ada:secret@jira.example.org", "can't have a user name or password.")]
    [InlineData("jira.example.org", "must be an absolute https URL.")]
    [InlineData("javascript:alert(1)", "must be an absolute https URL.")]
    [InlineData(null, "must be an absolute https URL.")]
    public void ASecretGoesOverHttps_OrToThisMachineOrAListedHost(string? url, string? wrong) =>
        Assert.Equal(wrong, SecretAddress.Check(url, new OutboundOptions { AllowedHosts = ["jira.internal"] }));
}
