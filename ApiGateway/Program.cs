using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Extensions;

var builder = WebApplication.CreateBuilder(args);
AddBackend("orders", "http://localhost:5001");
AddBackend("payments", "http://localhost:5002");

var app = builder.Build();
app.MapMethods("/api/orders", ["GET", "POST"], ForwardTo("orders"));
app.MapMethods("/api/orders/{orderId:guid}", ["GET"], ForwardTo("orders"));
app.MapMethods("/api/accounts", ["POST"], ForwardTo("payments"));
app.MapMethods("/api/accounts/top-ups", ["POST"], ForwardTo("payments"));
app.MapMethods("/api/accounts/balance", ["GET"], ForwardTo("payments"));
app.Run();

void AddBackend(string name, string fallback)
{
    builder.Services.AddHttpClient(name, client =>
    {
        client.BaseAddress = new Uri(builder.Configuration[$"Services:{name}"] ?? fallback);
        client.Timeout = Timeout.InfiniteTimeSpan;
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });
}

static Func<HttpContext, IHttpClientFactory, Task> ForwardTo(string backend) => async (context, clients) =>
{
    using var client = clients.CreateClient(backend);
    using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method),
        UriHelper.BuildRelative(context.Request.PathBase, context.Request.Path, context.Request.QueryString));
    if (context.Request.Headers.TryGetValue("user_id", out var userId))
        request.Headers.TryAddWithoutValidation("user_id", userId.AsEnumerable());

    if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
    {
        request.Content = new StreamContent(context.Request.Body);
        if (context.Request.ContentType is { } contentType)
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
    }

    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    timeout.CancelAfter(TimeSpan.FromSeconds(15));
    try
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        context.Response.StatusCode = (int)response.StatusCode;
        if (response.Headers.Location is { } location)
            context.Response.Headers.Location = location.ToString();

        context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
        await response.Content.CopyToAsync(context.Response.Body, timeout.Token);
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
        await WriteErrorAsync(context, StatusCodes.Status504GatewayTimeout, "Downstream service timed out.");
    }
    catch (HttpRequestException)
    {
        await WriteErrorAsync(context, StatusCodes.Status502BadGateway, "Downstream service is unavailable.");
    }
};

static async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
{
    if (context.Response.HasStarted)
    {
        context.Abort();
        return;
    }

    context.Response.Clear();
    context.Response.StatusCode = statusCode;
    await context.Response.WriteAsJsonAsync(new { error = message });
}
