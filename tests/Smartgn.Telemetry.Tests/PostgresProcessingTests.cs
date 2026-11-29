using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Smartgn.Telemetry.Application;
using Smartgn.Telemetry.Domain;
using Smartgn.Telemetry.Infrastructure;

namespace Smartgn.Telemetry.Tests;

public class PostgresProcessingTests
{
    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task SummariesRetainCounterResetsAndKeepOwnershipVersionsIsolated()
    {
        var connectionString = Environment.GetEnvironmentVariable("TELEMETRY_TEST_DB")!;
        await using var server = NpgsqlDataSource.Create(connectionString);
        var schema = $"telemetry_history_{Guid.NewGuid():N}";
        await ExecuteAsync(server, $"CREATE SCHEMA {schema}");
        try
        {
            var options = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
            await using var database = NpgsqlDataSource.Create(options.ConnectionString);
            using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var inbox = new PostgresTelemetryInbox(database, new(100, 3, 1, 1),
                services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(),
                NullLogger<PostgresTelemetryInbox>.Instance);
            await inbox.InitializeAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var archived = new DateTimeOffset(now.UtcDateTime.Date.AddDays(-45), TimeSpan.Zero);
            using var legacy = new InfluxDeviceAssociationStore(new() { Token = "unused-test-token" },
                NullLogger<InfluxDeviceAssociationStore>.Instance);
            var associations = new PostgresDeviceAssociationStore(database, legacy);
            var history = new PostgresConsumptionHistory(database, associations, new HistoryClock(now));
            await ExecuteAsync(database, $"UPDATE telemetry_history_start SET start_ticks = {archived.UtcTicks}");
            await ExecuteAsync(database, "INSERT INTO telemetry_association_import DEFAULT VALUES");
            await associations.SaveAsync(new("meter", 1, "owner", "property", "point", archived, archived.AddDays(1)), ct);
            await associations.SaveAsync(new("meter", 2, "different-owner", "property", "point", archived.AddDays(1), null), ct);

            async Task Record(long version, int sequence, DateTimeOffset at, double counter)
            {
                var reading = new TelemetryReading("meter", $"sample-{sequence}", sequence, at, now,
                    new Dictionary<string, double> { ["totalVolumeM3"] = counter }, TelemetryFreshness.Delayed, version);
                Assert.Equal(IngestionOutcome.Accepted, await inbox.EnqueueAsync(reading, ct));
                Assert.True(await inbox.ProcessNextAsync("influx", (_, _) => Task.CompletedTask, ct));
                Assert.True(await inbox.ProcessNextAsync("alerting", (_, _) => Task.CompletedTask, ct));
                Assert.Equal(IngestionOutcome.Duplicate, await inbox.EnqueueAsync(reading, ct));
            }

            await Record(1, 1, archived.AddMinutes(10), 10);
            await Record(1, 2, archived.AddMinutes(20), 15);
            await Record(1, 3, archived.AddMinutes(70), 2);
            await Record(1, 5, archived.AddMinutes(90), 8);
            await Record(1, 4, archived.AddMinutes(80), 4);
            await Record(2, 6, archived.AddDays(1).AddMinutes(10), 100);
            await Record(2, 7, archived.AddDays(1).AddMinutes(20), 109);

            var result = await history.QueryAsync("owner", ["point"], archived, archived.AddDays(2), ct);
            var owned = Assert.Single(result.Meters);
            Assert.Equal(11m, owned.VolumeM3);
            Assert.Equal(5, owned.SampleCount);
            Assert.True(owned.Complete);
            var other = await history.QueryAsync("different-owner", ["point"], archived, archived.AddDays(2), ct);
            Assert.Equal(9m, Assert.Single(other.Meters).VolumeM3);
            Assert.Empty((await history.QueryAsync("stranger", ["point"], archived, archived.AddDays(2), ct)).Meters);
            var partial = await history.QueryAsync("owner", ["point"], archived.AddMinutes(15), archived.AddDays(1), ct);
            Assert.False(Assert.Single(partial.Meters).Complete);

            var recent = new DateTimeOffset(now.UtcDateTime.Date.AddDays(-1), TimeSpan.Zero);
            await Record(2, 8, recent.AddMinutes(10), 200);
            await Record(2, 10, recent.AddMinutes(30), 215);
            await Record(2, 9, recent.AddMinutes(20), 4);
            var recentResult = await history.QueryAsync("different-owner", ["point"], recent, recent.AddDays(1), ct);
            Assert.Equal(211m, Assert.Single(recentResult.Meters).VolumeM3);
            await history.ExpireAsync(now.AddDays(31), ct);
            await using var count = database.CreateCommand("SELECT count(*) FROM telemetry_counter_sample");
            Assert.Equal(0L, await count.ExecuteScalarAsync(ct));
            var retained = await history.QueryAsync("different-owner", ["point"], recent, recent.AddDays(1), ct);
            Assert.Equal(211m, Assert.Single(retained.Meters).VolumeM3);

            await history.ExpireAsync(now.AddMonths(13), ct);
            Assert.Empty((await history.QueryAsync("owner", ["point"], archived, archived.AddDays(2), ct)).Meters);
        }
        finally
        {
            await ExecuteAsync(server, $"DROP SCHEMA {schema} CASCADE");
        }
    }

    private sealed class HistoryClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task ConcurrentReplayAndStageRecoveryPreservePendingReadings()
    {
        var connectionString = Environment.GetEnvironmentVariable("TELEMETRY_TEST_DB")!;

        // A separate schema lets the fixture run repeatedly without touching other tables.
        await using var server = NpgsqlDataSource.Create(connectionString);
        var schema = $"telemetry_test_{Guid.NewGuid():N}";
        await ExecuteAsync(server, $"CREATE SCHEMA {schema}");
        try
        {
            var options = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
            using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            PostgresTelemetryInbox Inbox(NpgsqlDataSource database) =>
                new(database, new(2, 1, 1, 1),
                    services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(),
                    NullLogger<PostgresTelemetryInbox>.Instance);

            var now = DateTimeOffset.UtcNow;
            var first = new TelemetryReading("meter", "first", 1, now, now,
                new Dictionary<string, double> { ["pressureKpa"] = 3 }, TelemetryFreshness.Current, 1);
            var second = first with { EventId = "second", SequenceNumber = 2 };
            await using (var database = NpgsqlDataSource.Create(options.ConnectionString))
            {
                var inbox = Inbox(database);
                await inbox.InitializeAsync(ct);
                var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => inbox.EnqueueAsync(first, ct)));
                Assert.Single(outcomes, value => value == IngestionOutcome.Accepted);
                Assert.Equal(7, outcomes.Count(value => value == IngestionOutcome.Duplicate));
                Assert.Equal(IngestionOutcome.Conflict,
                    await inbox.EnqueueAsync(first with { SequenceNumber = 99 }, ct));
                Assert.Equal(IngestionOutcome.Accepted, await inbox.EnqueueAsync(second, ct));
                Assert.Equal(IngestionOutcome.StoreUnavailable,
                    await inbox.EnqueueAsync(first with { EventId = "third" }, ct));

                Assert.True(await inbox.ProcessNextAsync("influx",
                    (_, _) => throw new IOException("Simulated unavailable store"), ct));
                Assert.Equal(2, await inbox.CountPendingAsync("meter", 1, ct));
            }

            await using (var database = NpgsqlDataSource.Create(options.ConnectionString))
            {
                var inbox = Inbox(database);
                await inbox.InitializeAsync(ct);
                await ExecuteAsync(database, "SELECT telemetry_requeue('meter', 'first')");
                var slots = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
                Task Write(TelemetryReading reading, CancellationToken _)
                {
                    Assert.Equal(now, reading.MeasuredAt);
                    Assert.True(slots.TryAdd(reading.EventId, reading.PointSlot));
                    return Task.CompletedTask;
                }

                await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => inbox.ProcessNextAsync("influx", Write, ct)));
                Assert.Equal(0, slots["first"]);
                Assert.Equal(1, slots["second"]);
                var receipts = new HashSet<string>();
                Assert.True(await inbox.ProcessNextAsync("alerting", (reading, _) =>
                {
                    receipts.Add(reading.EventId);
                    throw new IOException("Simulated lost HTTP response after the receiver committed");
                }, ct));
                foreach (var eventId in receipts)
                {
                    await ExecuteAsync(database, $"SELECT telemetry_requeue('meter', '{eventId}')");
                }

                async Task Receive(TelemetryReading reading, CancellationToken _)
                {
                    receipts.Add(reading.EventId);
                    await Task.CompletedTask;
                }

                while (await inbox.ProcessNextAsync("alerting", Receive, ct))
                {
                }

                Assert.Equal(2, receipts.Count);
                Assert.Equal(0, await inbox.CountPendingAsync("meter", 1, ct));
                Assert.Equal(IngestionOutcome.Duplicate, await inbox.EnqueueAsync(first, ct));
                Assert.Equal(IngestionOutcome.Accepted,
                    await inbox.EnqueueAsync(first with { EventId = "third" }, ct));
            }
        }
        finally
        {
            await ExecuteAsync(server, $"DROP SCHEMA {schema} CASCADE");
        }
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task PersistsRegularAndPeakInboxLoadWithoutDuplicates()
    {
        var connectionString = Environment.GetEnvironmentVariable("TELEMETRY_TEST_DB")!;
        await using var server = NpgsqlDataSource.Create(connectionString);
        var schema = $"telemetry_load_{Guid.NewGuid():N}";
        await ExecuteAsync(server, $"CREATE SCHEMA {schema}");
        try
        {
            var options = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
            await using var database = NpgsqlDataSource.Create(options.ConnectionString);
            using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var ct = timeout.Token;
            var inbox = new PostgresTelemetryInbox(database, new(7000, 3, 4, 4),
                services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(),
                NullLogger<PostgresTelemetryInbox>.Instance);
            await inbox.InitializeAsync(ct);
            var measuredAt = DateTimeOffset.UtcNow;
            var metrics = new Dictionary<string, double> { ["pressureKpa"] = 3 };
            TelemetryReading Reading(int meter, int sequence) => new(
                $"meter-{meter}", $"sample-{sequence}", sequence, measuredAt, measuredAt,
                metrics, TelemetryFreshness.Current, 1);

            // Start each one-second batch on schedule and measure acknowledged commits.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var samples = new List<TimeSpan>();
            for (var second = 0; second <= 10; second++)
            {
                var delay = TimeSpan.FromSeconds(second) - clock.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
                var count = second == 10 ? 1000 : 500;
                var firstMeter = second == 10 ? 0 : second * 500;
                var sequence = second == 10 ? 2 : 1;
                var start = clock.Elapsed;
                await Parallel.ForEachAsync(Enumerable.Range(firstMeter, count),
                    new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct },
                    async (meter, token) =>
                        Assert.Equal(IngestionOutcome.Accepted,
                            await inbox.EnqueueAsync(Reading(meter, sequence), token)));
                samples.Add(clock.Elapsed - start);
            }
            var replay = await inbox.EnqueueAsync(Reading(0, 2), ct);
            Assert.Equal(IngestionOutcome.Duplicate, replay);
            await using var stored = database.CreateCommand("""
                SELECT count(*), count(DISTINCT device_id) FROM telemetry_processing
                """);
            await using var rows = await stored.ExecuteReaderAsync(ct);
            Assert.True(await rows.ReadAsync(ct));
            Assert.Equal(6000, rows.GetInt64(0));
            Assert.Equal(5000, rows.GetInt64(1));
            Assert.True(samples.Max() <= TimeSpan.FromSeconds(1),
                $"Slowest regular batch: {samples.Take(10).Max().TotalMilliseconds:F0} ms; " +
                $"peak batch: {samples[^1].TotalMilliseconds:F0} ms.");
        }
        finally
        {
            await ExecuteAsync(server, $"DROP SCHEMA {schema} CASCADE");
        }
    }

    private static async Task ExecuteAsync(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}

internal sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TELEMETRY_TEST_DB")))
        {
            Skip = "Set TELEMETRY_TEST_DB to a disposable PostgreSQL database.";
        }
    }
}
