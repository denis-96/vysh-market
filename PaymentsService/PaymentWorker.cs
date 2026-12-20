namespace VyshMarket.Payments;

public sealed class PaymentWorker(AccountsStore accounts, ILogger<PaymentWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await accounts.ProcessNextPaymentAsync(stoppingToken))
                    await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Payment processing interrupted. Retrying.");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }
}
