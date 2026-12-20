using System.Text.Json.Serialization;

namespace VyshMarket.Messaging;

public static class Queues
{
    public const string PaymentRequested = "vyshmarket.payment.requested";
    public const string PaymentCompleted = "vyshmarket.payment.completed";
}

public sealed record PaymentRequested(Guid OrderId, Guid UserId, decimal Amount);

public sealed record PaymentCompleted(
    Guid OrderId, Guid UserId, [property: JsonRequired] string? FailureReason);

public static class PaymentFailure
{
    public const string AccountNotFound = "ACCOUNT_NOT_FOUND";
    public const string InsufficientFunds = "INSUFFICIENT_FUNDS";
}

public static class Money
{
    public const decimal MaxBalance = 9_999_999_999_999_999.99m;

    public static bool IsValidAmount(decimal amount) =>
        amount > 0 && amount <= MaxBalance && decimal.Round(amount, 2) == amount;
}
