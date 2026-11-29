using Smartgn.Telemetry.Application;

namespace Smartgn.Telemetry.Infrastructure;

/// <summary>Runs independent time-series writers and HTTP delivery workers.</summary>
public sealed class TelemetryEventFlushWorker(
    PostgresTelemetryInbox inbox,
    ITelemetryStore store,
    PostgresConsumptionHistory history,
    IDeviceAssociationStore associations,
    ITelemetryEventPublisher publisher,
    DurableTelemetrySettings settings,
    TimeProvider clock,
    ILogger<TelemetryEventFlushWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            Enumerable.Range(0, settings.InfluxWorkers).Select(_ => DrainAsync("influx", stoppingToken))
                .Concat(Enumerable.Range(0, settings.AlertingWorkers).Select(_ => DrainAsync("alerting", stoppingToken)))
                .Append(ReportOccupancyAsync(stoppingToken))
                .Append(ExpireHistoryAsync(stoppingToken)));

    private async Task DrainAsync(string stage, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await inbox.ProcessNextAsync(stage, WriteAsync, stoppingToken))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Telemetry {Stage} worker could not access the processing ledger", stage);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }

        async Task WriteAsync(Domain.TelemetryReading reading, CancellationToken cancellationToken)
        {
            if (stage == "influx")
            {
                if (reading.Metrics.ContainsKey("totalVolumeM3"))
                {
                    var association = await associations.FindAsync(
                        reading.DeviceId, reading.AssociationVersion, cancellationToken);
                    if (association is null)
                        throw new InvalidOperationException("telemetry_association_unavailable");
                }
                if (reading.MeasuredAt >= clock.GetUtcNow() - Domain.TelemetryRules.RetentionDetail)
                {
                    await store.SaveAsync(reading, cancellationToken);
                }
                return;
            }

            await publisher.PublishAsync(new TelemetryProcessedEvent(
                reading.DeviceId, reading.EventId, reading.SequenceNumber, reading.MeasuredAt,
                reading.ReceivedAt, reading.AssociationVersion, reading.Metrics), cancellationToken);
        }
    }

    private async Task ExpireHistoryAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await history.ExpireAsync(clock.GetUtcNow(), stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not prune telemetry history");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ReportOccupancyAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await inbox.ReportOccupancyAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not measure durable telemetry occupancy");
            }
        }
    }
}
