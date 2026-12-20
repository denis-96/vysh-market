using Microsoft.AspNetCore.Mvc;
using Npgsql;
using VyshMarket.Messaging;
using VyshMarket.Payments;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.Services.AddMarketDatabase(builder.Configuration);
builder.Services.AddSingleton<AccountsStore>();
builder.Services.AddHostedService<PaymentWorker>();
builder.Services.AddMarketMessaging<PaymentRequested>(builder.Configuration, Queues.PaymentRequested,
    Queues.PaymentCompleted,
    (message, id) => id != Guid.Empty && message.OrderId == id && message.UserId != Guid.Empty
        && Money.IsValidAmount(message.Amount),
    (services, message, ct) => services.GetRequiredService<AccountsStore>().EnqueuePaymentAsync(message, ct));

var app = builder.Build();
app.UseExceptionHandler();
await app.Services.GetRequiredService<NpgsqlDataSource>().InitializeAsync(app.Lifetime.ApplicationStopping);

app.MapPost("/api/accounts", async (
    [FromHeader(Name = "user_id")] Guid userId, AccountsStore accounts, CancellationToken ct) =>
{
    if (userId == Guid.Empty)
        return Results.BadRequest(new { error = "Provide a non-empty user_id." });

    return await accounts.CreateAsync(userId, ct)
        ? Results.Created("/api/accounts/balance", new Account(userId, 0))
        : Results.Conflict(new { error = "Account already exists." });
});

app.MapPost("/api/accounts/top-ups", async (
    [FromHeader(Name = "user_id")] Guid userId, TopUp request, AccountsStore accounts, CancellationToken ct) =>
{
    if (userId == Guid.Empty || !Money.IsValidAmount(request.Amount))
        return Results.BadRequest(new { error = "Provide a non-empty user_id and a positive amount with up to two fractional digits." });

    var (balance, limitExceeded) = await accounts.TopUpAsync(userId, request.Amount, ct);
    if (limitExceeded)
        return Results.Conflict(new { error = "Maximum balance exceeded." });

    return balance is null ? Results.NotFound() : Results.Ok(new Account(userId, balance.Value));
});

app.MapGet("/api/accounts/balance", async (
    [FromHeader(Name = "user_id")] Guid userId, AccountsStore accounts, CancellationToken ct) =>
{
    if (userId == Guid.Empty)
        return Results.BadRequest(new { error = "Provide a non-empty user_id." });

    var balance = await accounts.GetBalanceAsync(userId, ct);
    return balance is null ? Results.NotFound() : Results.Ok(new Account(userId, balance.Value));
});

app.Run();
