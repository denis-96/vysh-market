using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace VyshMarket.Messaging;

public sealed class Outbox(NpgsqlDataSource database)
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task AddAsync<T>(
        NpgsqlTransaction transaction, Guid id, T message, CancellationToken ct)
    {
        await using var command = transaction.Command("INSERT INTO outbox (id, payload) VALUES (@id, @payload)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(message, JsonOptions));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> PublishNextAsync(
        Func<Guid, string, CancellationToken, Task> publish, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var select = transaction.Command("""
            SELECT id, payload FROM outbox
            ORDER BY sequence
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """);

        Guid id;
        string payload;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return false;

            id = reader.GetGuid(0);
            payload = reader.GetString(1);
        }

        await publish(id, payload, ct);

        await using var delete = transaction.Command("DELETE FROM outbox WHERE id = @id");
        delete.Parameters.AddWithValue("id", id);
        await delete.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
