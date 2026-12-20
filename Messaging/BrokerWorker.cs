using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace VyshMarket.Messaging;

public static class BrokerRegistration
{
    public static void AddMarketMessaging<T>(
        this IServiceCollection services,
        IConfiguration configuration,
        string incomingQueue,
        string outgoingQueue,
        Func<T, Guid, bool> isValid,
        Func<IServiceProvider, T, CancellationToken, Task> handle) where T : class
    {
        var host = configuration["RabbitMq:Host"] ?? "localhost";
        var user = configuration["RabbitMq:User"] ?? "guest";
        var password = configuration["RabbitMq:Password"] ?? "guest";
        services.AddSingleton<Outbox>();
        services.AddHostedService(provider => new BrokerWorker<T>(
            new ConnectionFactory
            {
                HostName = host,
                UserName = user,
                Password = password,
                AutomaticRecoveryEnabled = false,
                ClientProvidedName = incomingQueue
            },
            provider.GetRequiredService<Outbox>(),
            incomingQueue,
            outgoingQueue,
            isValid,
            (message, ct) => handle(provider, message, ct),
            provider.GetRequiredService<ILogger<BrokerWorker<T>>>()));
    }
}

internal sealed class BrokerWorker<T>(
    ConnectionFactory factory,
    Outbox outbox,
    string incomingQueue,
    string outgoingQueue,
    Func<T, Guid, bool> isValid,
    Func<T, CancellationToken, Task> handle,
    ILogger<BrokerWorker<T>> logger) : BackgroundService where T : class
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RetryAsync(PublishAsync, outgoingQueue, stoppingToken),
                     RetryAsync(ConsumeAsync, incomingQueue, stoppingToken));

    private async Task RetryAsync(
        Func<CancellationToken, Task> run, string queue, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await run(ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Messaging on {Queue} interrupted. Retrying.", queue);
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    private async Task PublishAsync(CancellationToken ct)
    {
        await using var connection = await factory.CreateConnectionAsync(ct);
        var options = new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);
        await using var channel = await connection.CreateChannelAsync(options, ct);
        await DeclareQueueAsync(channel, outgoingQueue, ct);

        while (channel.IsOpen && !ct.IsCancellationRequested)
        {
            if (!await outbox.PublishNextAsync(PublishConfirmedAsync, ct))
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }

        async Task PublishConfirmedAsync(Guid id, string payload, CancellationToken token)
        {
            var properties = new BasicProperties
            {
                MessageId = id.ToString(),
                ContentType = "application/json",
                Persistent = true
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await channel.BasicPublishAsync("", outgoingQueue, mandatory: true,
                properties, Encoding.UTF8.GetBytes(payload), timeout.Token);
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await DeclareQueueAsync(channel, incomingQueue, ct);
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, cancellationToken: ct);

        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, _) =>
        {
            stopped.TrySetResult();
            return Task.CompletedTask;
        };
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.UnregisteredAsync += (_, _) =>
        {
            stopped.TrySetResult();
            return Task.CompletedTask;
        };
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            try
            {
                var message = ReadMessage(delivery);
                if (message is null)
                {
                    logger.LogWarning("Rejected malformed message on {Queue}: {MessageId}",
                        incomingQueue, delivery.BasicProperties.MessageId);
                    await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken: ct);
                    return;
                }

                await handle(message, ct);
                await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken: ct);
            }
            catch (Exception exception)
            {
                // Disposing the channel requeues the unacknowledged delivery.
                stopped.TrySetException(exception);
            }
        };

        await channel.BasicConsumeAsync(incomingQueue, autoAck: false, consumer, ct);
        await stopped.Task.WaitAsync(ct);
    }

    private T? ReadMessage(BasicDeliverEventArgs delivery)
    {
        try
        {
            var message = JsonSerializer.Deserialize<T>(delivery.Body.Span, Outbox.JsonOptions);
            return message is not null
                && Guid.TryParse(delivery.BasicProperties.MessageId, out var id)
                && isValid(message, id) ? message : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task DeclareQueueAsync(IChannel channel, string queue, CancellationToken ct)
    {
        var invalidQueue = queue + ".invalid";
        await channel.QueueDeclareAsync(invalidQueue, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: ct);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = invalidQueue
            },
            cancellationToken: ct);
    }
}
