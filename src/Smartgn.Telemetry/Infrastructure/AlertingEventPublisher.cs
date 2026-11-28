using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Smartgn.Telemetry.Application;
using Smartgn.Telemetry.Domain;

namespace Smartgn.Telemetry.Infrastructure;

/// <summary>
/// HTTP publisher of <c>TelemetryProcessed</c> to the Alerting &amp;
/// Notifications sink, guarded by the QAS18 circuit (2 s timeout, open after
/// 5 consecutive failures, probe after 30 s). The local outbox keeps the
/// events when the circuit is open, so delivery stays at-least-once.
/// </summary>
public sealed class AlertingEventPublisher(
    HttpClient httpClient,
    string sinkUrl,
    IDeviceAssociationStore associations,
    CircuitBreaker circuit,
    ILogger<AlertingEventPublisher> logger) : ITelemetryEventPublisher
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public async Task PublishAsync(TelemetryProcessedEvent telemetryEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(telemetryEvent);

        if (!circuit.CanAttempt())
        {
            throw new InvalidOperationException("alerting_circuit_open");
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TelemetryRules.RequestTimeout);

            var association = await associations.FindAsync(
                telemetryEvent.DeviceId,
                telemetryEvent.AssociationVersion,
                timeout.Token);
            if (association is null)
            {
                throw new InvalidOperationException("telemetry_association_unavailable");
            }

            var json = JsonSerializer.Serialize(
                ToAlertingEvent(telemetryEvent, association), SerializerOptions);
            using var request = new HttpRequestMessage(HttpMethod.Post, sinkUrl)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            var correlationKey = Encoding.UTF8.GetBytes($"{telemetryEvent.DeviceId}/{telemetryEvent.EventId}");
            var correlationId = new Guid(SHA256.HashData(correlationKey).AsSpan(0, 16));
            request.Headers.Add("X-Correlation-Id", correlationId.ToString());
            using var response = await httpClient.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();

            circuit.RecordSuccess();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            circuit.RecordFailure();
            logger.LogWarning("TelemetryProcessed publish timed out towards {SinkUrl}", sinkUrl);
            throw new TimeoutException("alerting_publish_timeout");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            circuit.RecordFailure();
            logger.LogWarning("TelemetryProcessed publish failed towards {SinkUrl}", sinkUrl);
            throw;
        }
    }

    private static AlertingTelemetryEvent ToAlertingEvent(
        TelemetryProcessedEvent telemetryEvent,
        DeviceAssociation association)
    {
        var metrics = telemetryEvent.Metrics;
        return new AlertingTelemetryEvent(
            telemetryEvent.EventId,
            telemetryEvent.DeviceId,
            association.PropertyId,
            association.PointId,
            association.AccountId,
            telemetryEvent.MeasuredAt,
            telemetryEvent.ProcessedAt,
            Metric(metrics, "totalVolumeM3", "consumptionM3", "volumeM3"),
            Metric(metrics, "pressureKpa", "pressureKPa"),
            BooleanMetric(metrics, "gasDetected", "gasPresence"),
            BooleanMetric(metrics, "observedValveOpen", "valveOpen"),
            BooleanMetric(metrics, "leakDetected"),
            BooleanMetric(metrics, "autonomousActuationReported"),
            Metric(metrics, "actuationResultCode") switch
            {
                0 => "UNKNOWN",
                1 => "SUCCEEDED",
                2 => "FAILED",
                _ => null,
            });
    }

    private static double? Metric(IReadOnlyDictionary<string, double> metrics, params string[] names)
    {
        foreach (var name in names)
        {
            if (metrics.TryGetValue(name, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool? BooleanMetric(IReadOnlyDictionary<string, double> metrics, params string[] names) =>
        Metric(metrics, names) is { } value ? value != 0 : null;

    private sealed record AlertingTelemetryEvent(
        string EventId,
        string DeviceId,
        string PropertyId,
        string SupplyPointId,
        string AccountId,
        DateTimeOffset MeasuredAt,
        DateTimeOffset ReceivedAt,
        double? ConsumptionM3,
        double? PressureKpa,
        bool? GasPresence,
        bool? ValveOpen,
        bool? LeakDetected,
        bool? AutonomousActuationReported,
        string? AutonomousActuationResult);
}
