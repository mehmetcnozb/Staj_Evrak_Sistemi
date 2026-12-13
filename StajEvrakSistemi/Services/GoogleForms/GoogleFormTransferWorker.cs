using Microsoft.Data.Sqlite;

namespace StajEvrakSistemi.Services.GoogleForms;

public sealed class GoogleFormTransferWorker(GoogleFormTransferStore transfers, GoogleFormClient client,
    TimeProvider clock, ILogger<GoogleFormTransferWorker> logger) : BackgroundService
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!client.IsConfigured)
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessNextAsync(stoppingToken))
                    continue;
            }
            catch (SqliteException exception)
            {
                logger.LogWarning("Google Form kuyruğuna erişilemedi (SQLite hata kodu {ErrorCode}).", exception.SqliteErrorCode);
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!client.IsConfigured || transfers.ClaimNext(clock.GetUtcNow(), Lease) is not { } transfer)
            return false;

        var result = await client.SendAsync(transfer, cancellationToken);
        DateTimeOffset? retryAt = result.Retryable && transfer.AttemptCount < MaxAttempts
            ? clock.GetUtcNow().AddSeconds(15 * Math.Pow(2, transfer.AttemptCount - 1)) : null;
        transfers.FinishAttempt(transfer, result, retryAt);
        return true;
    }
}
