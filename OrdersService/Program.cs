using Microsoft.AspNetCore.Mvc;
using Npgsql;
using VyshMarket.Messaging;
using VyshMarket.Orders;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.Services.AddMarketDatabase(builder.Configuration);
builder.Services.AddSingleton<OrdersStore>();
builder.Services.AddMarketMessaging<PaymentCompleted>(builder.Configuration, Queues.PaymentCompleted,
    Queues.PaymentRequested,
    (message, id) => id != Guid.Empty && message.OrderId == id && message.UserId != Guid.Empty
        && message.FailureReason is null or PaymentFailure.AccountNotFound or PaymentFailure.InsufficientFunds,
    (services, message, ct) => services.GetRequiredService<OrdersStore>().ApplyPaymentAsync(message, ct));

var app = builder.Build();
app.UseExceptionHandler();
await app.Services.GetRequiredService<NpgsqlDataSource>().InitializeAsync(app.Lifetime.ApplicationStopping);

app.MapPost("/api/orders", async (
    [FromHeader(Name = "user_id")] Guid userId, CreateOrder request, OrdersStore orders, CancellationToken ct) =>
{
    var description = request.Description?.Trim();
    if (userId == Guid.Empty || !Money.IsValidAmount(request.Amount)
        || string.IsNullOrEmpty(description) || description.Length > 500 || description.Contains('\0'))
    {
        return Results.BadRequest(new { error = "Provide a non-empty user_id, a positive amount with up to two fractional digits, and a description of 1–500 characters." });
    }

    var order = await orders.CreateAsync(userId, request.Amount, description, ct);
    return Results.Created($"/api/orders/{order.Id}", order);
});

app.MapGet("/api/orders", async (
    [FromHeader(Name = "user_id")] Guid userId, OrdersStore orders, CancellationToken ct) =>
    userId == Guid.Empty
        ? Results.BadRequest(new { error = "Provide a non-empty user_id." })
        : Results.Ok(await orders.ListAsync(userId, ct)));

app.MapGet("/api/orders/{orderId:guid}", async (
    Guid orderId, [FromHeader(Name = "user_id")] Guid userId, OrdersStore orders, CancellationToken ct) =>
{
    if (userId == Guid.Empty)
        return Results.BadRequest(new { error = "Provide a non-empty user_id." });

    var order = await orders.GetAsync(userId, orderId, ct);
    return order is null ? Results.NotFound() : Results.Ok(order);
});

app.Run();
