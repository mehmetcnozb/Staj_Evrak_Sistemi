using Microsoft.Data.Sqlite;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services;

public sealed class Ek16AnalysisWorker(Ek16AnalysisStore store, Ek16DocumentReader reader,
    TimeProvider clock, ILogger<Ek16AnalysisWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Bekleyen belgeler uygulamanın açılışını geciktirmesin.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = clock.GetUtcNow();
                long leaseUntil = now.AddMinutes(5).ToUnixTimeSeconds();
                var document = store.ClaimNext(now.ToUnixTimeSeconds(), leaseUntil);
                if (document is not null)
                {
                    store.Save(Analyze(document), leaseUntil);
                    continue;
                }
            }
            catch (SqliteException error)
            {
                logger.LogWarning(error, "Ek-16 analiz kuyruğuna erişilemedi.");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    private Ek16DocumentReading Analyze(Ek16Document document)
    {
        try
        {
            return reader.ReadDetailed(document);
        }
        catch (Exception error)
        {
            logger.LogError(error, "Ek-16 belgesi analiz edilemedi. Belge numarası {DocumentId}.", document.Id);
            return new(document.Id, Ek16TextParser.Empty, "Ek-16 belgesi analiz edilemedi.");
        }
    }
}
