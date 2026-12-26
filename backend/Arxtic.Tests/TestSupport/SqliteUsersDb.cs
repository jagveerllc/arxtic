using Arxtic.Infrastructure.Users;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Arxtic.Tests.TestSupport;

/// <summary>The tables of the shared packages in memory, such as the API keys, for tests without a database.</summary>
internal sealed class SqliteUsersDb(DbContextOptions<UsersDbContext> options) : UsersDbContext(options)
{
    // SQLite can't compare times with an offset.
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToBinaryConverter>();

    /// <summary>A new database that lives as long as its connection. Each context opens its own.</summary>
    public static SqliteConnection Create()
    {
        var connection = new SqliteConnection($"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        connection.Open();
        using var db = Open(connection);
        db.Database.EnsureCreated();
        return connection;
    }

    public static UsersDbContext Open(SqliteConnection connection) =>
        new SqliteUsersDb(new DbContextOptionsBuilder<UsersDbContext>().UseSqlite(connection.ConnectionString).Options);
}
