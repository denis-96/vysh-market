using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace VyshMarket.Messaging;

public static class Database
{
    public static void AddMarketDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Database")
            ?? throw new InvalidOperationException("ConnectionStrings:Database is required.");
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
    }

    public static async Task InitializeAsync(this NpgsqlDataSource dataSource, CancellationToken ct)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Schema.sql"), ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Service replicas may initialize their shared database at the same time.
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(1);\n" + sql, connection, transaction);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public static NpgsqlCommand Command(this NpgsqlTransaction transaction, string sql) =>
        new(sql, transaction.Connection, transaction);
}
