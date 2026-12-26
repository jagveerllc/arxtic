using Arxtic.Infrastructure.Database;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.Database;

/// <summary>Checks the DbContexts without a database. backend/scripts/check-migrations.sh checks their migrations.</summary>
public class MigrationModelTests
{
    private static readonly ServiceCollection Database = AddDatabase();
    private static readonly ServiceProvider Services = Database.BuildServiceProvider();

    /// <summary>Every context the app has registered, in the order of their migrations.</summary>
    internal static IReadOnlyList<Type> ContextTypes { get; } =
        [.. Database.Select(service => service.ServiceType).Where(type => type.IsSubclassOf(typeof(DbContext)))];

    internal static DbContext CreateDesignTimeContext(Type contextType) =>
        (DbContext)Services.CreateScope().ServiceProvider.GetRequiredService(contextType);

    [Fact]
    public void EveryDbContext_IsInTheDatabase()
    {
        var all = typeof(ArxticDatabase).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(DbContext)) && !t.IsAbstract);

        ContextTypes.Should().BeEquivalentTo(all);
    }

    /// <summary>
    /// All contexts share one schema, so tables, and index and constraint names (which are relations in
    /// PostgreSQL), must be unique across contexts.
    /// </summary>
    [Fact]
    public void Contexts_DoNotShareTableIndexOrConstraintNames()
    {
        var owners = new Dictionary<string, string>();
        var collisions = new List<string>();

        foreach (var contextType in ContextTypes)
        {
            using var context = CreateDesignTimeContext(contextType);
            var model = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();

            var names = model.Tables.SelectMany(table =>
                new[] { table.Name }
                    .Concat(table.Indexes.Select(i => i.Name))
                    .Concat(table.UniqueConstraints.Select(c => c.Name))
                    .Concat(table.ForeignKeyConstraints.Select(c => c.Name))
                    .Select(name => $"{table.Schema ?? "public"}.{name}"))
                .Distinct();

            foreach (var name in names)
            {
                if (owners.TryGetValue(name, out var owner))
                    collisions.Add($"{name} ({owner} and {contextType.Name})");
                else
                    owners[name] = contextType.Name;
            }
        }

        collisions.Should().BeEmpty();
        owners.Keys.Count(k => !k.Contains(".PK_") && !k.Contains(".IX_") && !k.Contains(".FK_")).Should().Be(68, "the tables");
    }

    private static ServiceCollection AddDatabase()
    {
        var services = new ServiceCollection();
        services.AddArxticDatabase(new ConfigurationBuilder().AddInMemoryCollection([new("Database:Host", "none")]).Build());
        return services;
    }
}
