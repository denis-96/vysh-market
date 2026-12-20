using Npgsql;
using NpgsqlTypes;
using VyshMarket.Messaging;

namespace VyshMarket.Orders;

public sealed record CreateOrder(decimal Amount, string? Description);

public sealed record Order(
    Guid Id, Guid UserId, decimal Amount, string Description, string Status,
    string? FailureReason, DateTime CreatedAt);

public sealed class OrdersStore(NpgsqlDataSource database)
{
    private const string Columns = "id, user_id, amount, description, status, failure_reason, created_at";

    public async Task<Order> CreateAsync(Guid userId, decimal amount, string description, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var insert = transaction.Command("""
            INSERT INTO orders (id, user_id, amount, description, status)
            VALUES (@id, @userId, @amount, @description, 'NEW')
            RETURNING created_at
            """);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("userId", userId);
        insert.Parameters.AddWithValue("amount", amount);
        insert.Parameters.AddWithValue("description", description);
        var createdAt = (DateTime)(await insert.ExecuteScalarAsync(ct))!;

        await Outbox.AddAsync(transaction, id, new PaymentRequested(id, userId, amount), ct);
        await transaction.CommitAsync(ct);
        return new Order(id, userId, amount, description, "NEW", null, createdAt);
    }

    public async Task<IReadOnlyList<Order>> ListAsync(Guid userId, CancellationToken ct)
    {
        await using var command = database.CreateCommand(
            $"SELECT {Columns} FROM orders WHERE user_id = @userId ORDER BY created_at DESC, id");
        command.Parameters.AddWithValue("userId", userId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var orders = new List<Order>();
        while (await reader.ReadAsync(ct))
            orders.Add(ReadOrder(reader));

        return orders;
    }

    public async Task<Order?> GetAsync(Guid userId, Guid orderId, CancellationToken ct)
    {
        await using var command = database.CreateCommand(
            $"SELECT {Columns} FROM orders WHERE user_id = @userId AND id = @id");
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("id", orderId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadOrder(reader) : null;
    }

    public async Task ApplyPaymentAsync(PaymentCompleted result, CancellationToken ct)
    {
        await using var command = database.CreateCommand("""
            UPDATE orders SET status = @status, failure_reason = @reason
            WHERE id = @id AND user_id = @userId AND status = 'NEW'
            """);
        command.Parameters.AddWithValue("id", result.OrderId);
        command.Parameters.AddWithValue("userId", result.UserId);
        command.Parameters.AddWithValue("status", result.FailureReason is null ? "FINISHED" : "CANCELLED");
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, (object?)result.FailureReason ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static Order ReadOrder(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2), reader.GetString(3),
            reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetDateTime(6));
}
