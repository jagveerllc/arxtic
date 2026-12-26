using Arxtic.Application.Common;
using Arxtic.Domain.Assistant;
using Arxtic.Infrastructure.Assistant;
using Arxtic.Infrastructure.Database;
using Arxtic.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Assistant;

/// <summary>The <c>assistant_runs</c> table (C28.5) against a real database: what is stored, conflicts, the limits' counts, clean-up.</summary>
public sealed class PostgresAssistantRunsTests
{
    [PostgresFact]
    public async Task Runs_RoundTrip_CountForTheLimits_ConflictOnACancel_AndAreCleanedUp()
    {
        await using var database = TemporaryDatabase.Create();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Database"] = database.ConnectionString })
            .Build();
        await using var services = new ServiceCollection().AddLogging().AddArxticDatabase(configuration).BuildServiceProvider();
        await database.MigrateAsync();

        var user = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var run = new AssistantRun(Guid.NewGuid(), Guid.NewGuid(), user, Guid.NewGuid(), null, AssistantMode.Refine, "Shorter, please", null, now);
        await using (var scope = services.CreateAsyncScope())
        {
            var runs = new AssistantRunRepository(scope.ServiceProvider.GetRequiredService<AssistantDbContext>());
            await runs.AddAsync(run);
            await runs.SaveChangesAsync();
            run.RecordStep("read_document", "Reading the document");
            run.RecordModelCall(1000, 200);
            run.RecordModel("gemini-3.5-flash-lite");
            await runs.SaveChangesAsync();

            // A cancel from another scope (another process) wins over the run's next save.
            await using (var other = services.CreateAsyncScope())
            {
                var elsewhere = new AssistantRunRepository(other.ServiceProvider.GetRequiredService<AssistantDbContext>());
                var copy = (await elsewhere.GetByIdAsync(run.Id))!;
                copy.Cancel(DateTime.UtcNow).Should().BeTrue();
                await elsewhere.SaveChangesAsync();
            }
            run.Succeed("Done.", [], null, null, [], DateTime.UtcNow);
            var act = () => runs.SaveChangesAsync();
            await act.Should().ThrowAsync<ConflictException>();
            run.Status.Should().Be(AssistantRunStatus.Cancelled, "the run is reloaded as stored");
        }

        var done = new AssistantRun(Guid.NewGuid(), Guid.NewGuid(), user, null, Guid.NewGuid(), AssistantMode.Draft, "Write it", run.Id, now.AddMinutes(-5));
        done.AttachCreatedDocument(Guid.NewGuid());
        done.Succeed("x", [new AssistantCitation("s1", "a quote here", true, "Pricing", Guid.NewGuid(), null, null, "https://acme.example")],
            Guid.NewGuid(), new AssistantEditOutcome(2, 1, [new AssistantEditNote(1, "b2", "dropped", "OutsideScope")]),
            [new AssistantSectionProposal("Prices", "Keep current", "KeepCurrent", ["b1"], [new AssistantProposalSource(null, "https://acme.example")])],
            now, ["https://acme.example", "mailto:sales@acme.example"]);
        var stale = new AssistantRun(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, AssistantMode.Ask, "Hi", null, now.AddMinutes(-10));
        var old = new AssistantRun(Guid.NewGuid(), Guid.NewGuid(), user, Guid.NewGuid(), null, AssistantMode.Ask, "Hi", null, now.AddDays(-40));
        await using (var scope = services.CreateAsyncScope())
        {
            var runs = new AssistantRunRepository(scope.ServiceProvider.GetRequiredService<AssistantDbContext>());
            foreach (var r in new[] { done, stale, old })
                await runs.AddAsync(r);
            await runs.SaveChangesAsync();
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var runs = new AssistantRunRepository(scope.ServiceProvider.GetRequiredService<AssistantDbContext>());
            var read = (await runs.ReadAsync(done.Id))!;
            read.Mode.Should().Be(AssistantMode.Draft);
            read.Citations.Should().BeEquivalentTo(done.Citations);
            read.EditOutcome.Should().BeEquivalentTo(done.EditOutcome);
            read.Proposals.Should().BeEquivalentTo(done.Proposals);
            read.AllowedLinks.Should().Equal("https://acme.example", "mailto:sales@acme.example");
            (await runs.ReadAsync(run.Id))!.AllowedLinks.Should().BeEmpty("an older run, or one without an answer, keeps no link");
            read.PreviousRunId.Should().Be(run.Id);
            var first = (await runs.ReadAsync(run.Id))!;
            first.StepLog.Should().Equal(new AssistantStepEntry("read_document", "Reading the document"));
            (first.ModelCalls, first.PromptTokens, first.ModelName).Should().Be((1, 1000L, "gemini-3.5-flash-lite"));

            (await runs.CountStartedSinceAsync(user, now.AddHours(-1))).Should().Be(2);
            (await runs.FindRunningAsync(user, now.AddMinutes(-3))).Should().BeNull("the newest is cancelled");
            (await runs.FindRunningAsync(stale.UserId, now.AddMinutes(-30)))!.Id.Should().Be(stale.Id);

            (await runs.FailStaleAsync(now.AddMinutes(-3), "Stopped.", now)).Should().Be(2, "the stale run and the 40-day-old one");
            (await runs.ReadAsync(stale.Id))!.Status.Should().Be(AssistantRunStatus.Failed);
            (await runs.PruneAsync(now.AddDays(-30))).Should().Be(1);
            (await runs.ReadAsync(old.Id)).Should().BeNull();
        }
    }
}
