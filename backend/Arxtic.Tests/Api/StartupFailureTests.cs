using Arxtic.Api.Startup;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Arxtic.Tests.Api;

/// <summary>The one line a refused startup prints: down to the cause, behind wrappers.</summary>
public class StartupFailureTests
{
    [Fact]
    public void AWrappedFailure_ShowsEveryMessage_DownToTheCause()
    {
        var failure = new InvalidOperationException(
            "An exception has been raised that is likely due to a transient failure.",
            new NpgsqlException("Failed to connect to db.internal:5432", new IOException("Connection refused")));

        StartupTasks.DescribeFailure(failure).Should().Be(
            "An exception has been raised that is likely due to a transient failure: Failed to connect to db.internal:5432: Connection refused.");
    }

    [Fact]
    public async Task AnUnreachableDatabase_NamesTheHostAndTheCause()
    {
        await using var connection = new NpgsqlConnection("Host=127.0.0.1;Port=1;Username=x;Password=x;Timeout=3");

        var failure = await FluentActions.Invoking(() => connection.OpenAsync()).Should().ThrowAsync<Exception>();

        var line = StartupTasks.DescribeFailure(failure.Which);
        line.Should().Contain("127.0.0.1:1").And.NotContain("\n");
        line.Should().EndWith(failure.Which.GetBaseException().Message.TrimEnd('.') + ".");
    }

    [Theory]
    [InlineData("Host=db.internal;Port=5433;Database=arxtic;Username=arxtic;Password=s3cret-pass", null)]
    [InlineData(null, "db.internal")]
    public void ADatabaseFailure_WithoutTheHost_NamesItFromTheConnectionString_NeverThePassword(string? connectionString, string? host)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = connectionString,
                ["Database:Host"] = host,
                ["Database:Port"] = "5433",
                ["Database:Name"] = "arxtic",
                ["Database:Username"] = "arxtic",
                ["Database:Password"] = "s3cret-pass"
            })
            .Build();
        var failure = new InvalidOperationException(
            "An exception has been raised that is likely due to a transient failure.",
            new NpgsqlException("Exception while connecting", new IOException("Connection refused")));

        var line = StartupTasks.DescribeFailure(failure, configuration);

        line.Should().EndWith("Connection refused (database db.internal:5433).").And.NotContain("s3cret");
        StartupTasks.DescribeFailure(new NpgsqlException("Failed to connect to db.internal:5433"), configuration)
            .Should().Be("Failed to connect to db.internal:5433.", "it names the server already");
        StartupTasks.DescribeFailure(new InvalidOperationException("Collab:Url requires a secret."), configuration)
            .Should().Be("Collab:Url requires a secret.", "not a database failure");
    }

    [Fact]
    public void ASettingsFailure_IsOneLine_WithEachProblem()
    {
        var failure = new OptionsValidationException("Collab", typeof(object), ["Collab:Url requires Collab:InternalSecret and Collab:TokenSecret.", "Collab:TokenSecret must be at least 32 bytes long."]);

        StartupTasks.DescribeFailure(failure).Should().Be(
            "Collab:Url requires Collab:InternalSecret and Collab:TokenSecret.; Collab:TokenSecret must be at least 32 bytes long.");
    }
}
