using Npgsql;
using VyshMarket.Messaging;

namespace VyshMarket.Payments;

public sealed record Account(Guid UserId, decimal Balance);

public sealed record TopUp(decimal Amount);

public sealed class AccountsStore(NpgsqlDataSource database)
{
    public async Task<bool> CreateAsync(Guid userId, CancellationToken ct)
    {
        await using var command = database.CreateCommand(
            "INSERT INTO accounts (user_id) VALUES (@userId) ON CONFLICT (user_id) DO NOTHING");
        command.Parameters.AddWithValue("userId", userId);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<decimal?> GetBalanceAsync(Guid userId, CancellationToken ct)
    {
        await using var command = database.CreateCommand("SELECT balance FROM accounts WHERE user_id = @userId");
        command.Parameters.AddWithValue("userId", userId);
        return (decimal?)await command.ExecuteScalarAsync(ct);
    }

    public async Task<(decimal? Balance, bool LimitExceeded)> TopUpAsync(
        Guid userId, decimal amount, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var balance = await LockBalanceAsync(transaction, userId, ct);
        if (balance is null)
            return (null, false);

        var updated = balance.Value + amount;
        if (updated > Money.MaxBalance)
            return (null, true);

        await SetBalanceAsync(transaction, userId, updated, ct);
        await transaction.CommitAsync(ct);
        return (updated, false);
    }

    public async Task EnqueuePaymentAsync(PaymentRequested request, CancellationToken ct)
    {
        await using var inbox = database.CreateCommand("""
            INSERT INTO inbox (order_id, user_id, amount) VALUES (@orderId, @userId, @amount)
            ON CONFLICT (order_id) DO NOTHING
            """);
        inbox.Parameters.AddWithValue("orderId", request.OrderId);
        inbox.Parameters.AddWithValue("userId", request.UserId);
        inbox.Parameters.AddWithValue("amount", request.Amount);
        await inbox.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> ProcessNextPaymentAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var select = transaction.Command("""
            SELECT order_id, user_id, amount FROM inbox
            WHERE processed_at IS NULL
            ORDER BY sequence
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """);

        PaymentRequested request;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return false;

            request = new PaymentRequested(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2));
        }

        var balance = await LockBalanceAsync(transaction, request.UserId, ct);
        string? failureReason = null;
        if (balance is null)
            failureReason = PaymentFailure.AccountNotFound;
        else if (balance.Value < request.Amount)
            failureReason = PaymentFailure.InsufficientFunds;
        else
            await SetBalanceAsync(transaction, request.UserId, balance.Value - request.Amount, ct);

        await Outbox.AddAsync(transaction, request.OrderId,
            new PaymentCompleted(request.OrderId, request.UserId, failureReason), ct);

        await using var markProcessed = transaction.Command(
            "UPDATE inbox SET processed_at = now() WHERE order_id = @orderId");
        markProcessed.Parameters.AddWithValue("orderId", request.OrderId);
        await markProcessed.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static async Task<decimal?> LockBalanceAsync(NpgsqlTransaction transaction, Guid userId, CancellationToken ct)
    {
        await using var command = transaction.Command("SELECT balance FROM accounts WHERE user_id = @userId FOR UPDATE");
        command.Parameters.AddWithValue("userId", userId);
        return (decimal?)await command.ExecuteScalarAsync(ct);
    }

    private static async Task SetBalanceAsync(
        NpgsqlTransaction transaction, Guid userId, decimal balance, CancellationToken ct)
    {
        await using var command = transaction.Command("UPDATE accounts SET balance = @balance WHERE user_id = @userId");
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("balance", balance);
        await command.ExecuteNonQueryAsync(ct);
    }
}
