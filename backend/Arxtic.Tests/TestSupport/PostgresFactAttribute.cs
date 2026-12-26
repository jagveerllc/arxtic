using Arxtic.Infrastructure.Database;
using Jagveer.Platform.Runtime.Database;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Arxtic.Tests.TestSupport;

/// <summary>
/// A test that needs a real PostgreSQL server. Skipped unless <c>ARXTIC_TEST_POSTGRES</c> holds a connection
/// string for a user that may create databases, for example
/// <c>Host=localhost;Port=5432;Username=postgres;Password=postgres</c>.
/// </summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "ARXTIC_TEST_POSTGRES";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(ServerConnectionString))
            Skip = $"Set {EnvironmentVariable} to a PostgreSQL connection string to run this test.";
    }

    public static string? ServerConnectionString => Environment.GetEnvironmentVariable(EnvironmentVariable);
}

/// <summary>The theory form of <see cref="PostgresFactAttribute"/>.</summary>
public sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(PostgresFactAttribute.ServerConnectionString))
            Skip = $"Set {PostgresFactAttribute.EnvironmentVariable} to a PostgreSQL connection string to run this test.";
    }
}

/// <summary>
/// A uniquely named database on the <see cref="PostgresFactAttribute"/> server. It is not created up front
/// (<see cref="MigrateAsync"/> or the app creates it) and is dropped on dispose.
/// </summary>
public sealed class TemporaryDatabase : IAsyncDisposable
{
    private readonly string _serverConnectionString;

    private TemporaryDatabase(string serverConnectionString)
    {
        _serverConnectionString = serverConnectionString;
        Name = $"arxtic_test_{Guid.NewGuid():N}"[..28];
        ConnectionString = new NpgsqlConnectionStringBuilder(serverConnectionString) { Database = Name }.ConnectionString;
    }

    public string Name { get; }

    public string ConnectionString { get; }

    public static TemporaryDatabase Create() =>
        new(PostgresFactAttribute.ServerConnectionString
            ?? throw new InvalidOperationException($"{PostgresFactAttribute.EnvironmentVariable} is not set."));

    /// <summary>Creates it with all tables, as the chart's migration Job does.</summary>
    public async Task MigrateAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection([new("ConnectionStrings:Database", ConnectionString), new("Database:Migrate", "only")]);
        builder.Logging.ClearProviders();
        builder.Services.AddArxticDatabase(builder.Configuration);
        await builder.MigrateOnlyAsync();
    }

    public async Task<string?> TextAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    public async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        var admin = new NpgsqlConnectionStringBuilder(_serverConnectionString) { Database = "postgres" };
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{Name}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
    }
}
