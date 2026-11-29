using Npgsql;
using Smartgn.Telemetry.Domain;

namespace Smartgn.Telemetry.Infrastructure;

public sealed record HistoricalConsumption(string PointId, decimal VolumeM3, long SampleCount, bool Complete);

public sealed record ConsumptionHistory(
    DateTimeOffset AvailableFrom, IReadOnlyList<HistoricalConsumption> Meters);

public sealed class PostgresConsumptionHistory(
    NpgsqlDataSource database, PostgresDeviceAssociationStore associations, TimeProvider clock)
{
    public async Task<ConsumptionHistory> QueryAsync(
        string accountId, string[] pointIds, DateTimeOffset from, DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        await associations.ImportLegacyAsync(cancellationToken);
        var now = clock.GetUtcNow();
        await using var command = database.CreateCommand(Query);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("points", pointIds);
        command.Parameters.AddWithValue("from", from.UtcTicks);
        command.Parameters.AddWithValue("to", to.UtcTicks);
        command.Parameters.AddWithValue("summary_cutoff", now.UtcDateTime.AddMonths(-12).Date.Ticks);
        command.Parameters.AddWithValue("detail_cutoff", (now - TelemetryRules.RetentionDetail).UtcTicks);
        var meters = new List<HistoricalConsumption>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var availableFrom = new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero);
        while (await reader.ReadAsync(cancellationToken))
        {
            meters.Add(new HistoricalConsumption(reader.GetString(1), reader.GetDecimal(2),
                reader.GetInt64(3), reader.GetBoolean(4)));
        }
        return new ConsumptionHistory(availableFrom, meters);
    }

    public async Task ExpireAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Preserve the overlapping calendar day so a late event can still refresh its summary.
        await using var command = database.CreateCommand("""
            DELETE FROM telemetry_counter_sample WHERE measured_ticks < @detail_cutoff;
            DELETE FROM telemetry_consumption_summary WHERE bucket_ticks < @summary_day;
            """);
        command.Parameters.AddWithValue("detail_cutoff", (now - TelemetryRules.RetentionDetail).UtcTicks);
        command.Parameters.AddWithValue("summary_day", now.AddMonths(-12).UtcDateTime.Date.Ticks);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string Query = """
        WITH coverage AS (
            SELECT greatest(start_ticks, @summary_cutoff) AS start_ticks FROM telemetry_history_start
        ), scopes AS (
            SELECT a.*, greatest(@from, valid_from, coverage.start_ticks) AS range_start,
                   least(@to, valid_to) AS range_end
            FROM telemetry_association AS a CROSS JOIN coverage
            WHERE account_id = @account AND point_id = ANY(@points)
              AND greatest(@from, valid_from, coverage.start_ticks) < least(@to, valid_to)
        ), candidates AS (
            SELECT s.*, a.point_id, a.range_start, a.range_end,
                   (s.first_ticks >= a.range_start AND s.last_ticks < a.range_end) AS whole
            FROM scopes AS a JOIN telemetry_consumption_summary AS s USING (device_id, association_version)
            WHERE s.bucket_ticks >= a.range_start / 864000000000 * 864000000000
              AND s.bucket_ticks < a.range_end AND s.last_ticks >= a.range_start AND s.first_ticks < a.range_end
        ), selected AS (
            SELECT c.* FROM candidates AS c
            WHERE (c.daily AND c.whole)
               OR (NOT c.daily AND NOT EXISTS (
                    SELECT 1 FROM candidates AS d
                    WHERE d.daily AND d.whole AND d.device_id = c.device_id AND d.association_version = c.association_version
                      AND d.bucket_ticks = c.bucket_ticks / 864000000000 * 864000000000
               ))
        ), segments AS (
            SELECT device_id, association_version, point_id, bucket_ticks,
                   first_volume, last_volume, increase, sample_count, complete
            FROM selected WHERE whole
            UNION ALL
            SELECT s.device_id, s.association_version, s.point_id, s.bucket_ticks,
                   coalesce(edge.first_volume, 0), coalesce(edge.last_volume, 0),
                   coalesce(edge.increase, 0), edge.sample_count,
                   s.complete AND greatest(s.range_start, s.bucket_ticks) >= @detail_cutoff
            FROM selected AS s CROSS JOIN LATERAL (
                SELECT (array_agg(volume ORDER BY measured_ticks, sequence_number, point_slot))[1] AS first_volume,
                       (array_agg(volume ORDER BY measured_ticks DESC, sequence_number DESC, point_slot DESC))[1] AS last_volume,
                       sum(greatest(0, volume - previous_volume)) AS increase,
                       count(*) AS sample_count
                FROM (
                    SELECT *, lag(volume) OVER (ORDER BY measured_ticks, sequence_number, point_slot) AS previous_volume
                    FROM telemetry_counter_sample AS c
                    WHERE c.device_id = s.device_id AND c.association_version = s.association_version
                      AND c.measured_ticks >= greatest(s.range_start, s.bucket_ticks, @detail_cutoff)
                      AND c.measured_ticks < least(s.range_end, s.bucket_ticks + 36000000000)
                ) AS ordered_samples
            ) AS edge
            WHERE NOT s.whole AND (edge.sample_count > 0 OR NOT s.complete
                OR greatest(s.range_start, s.bucket_ticks) < @detail_cutoff)
        ), totals AS (
            SELECT point_id, sum(increase + greatest(0, first_volume - previous_last)) AS volume,
                   sum(sample_count)::bigint AS sample_count, bool_and(complete) AS complete
            FROM (
                SELECT *, lag(last_volume) OVER (PARTITION BY device_id, association_version ORDER BY bucket_ticks) AS previous_last
                FROM segments
            ) AS ordered_segments
            GROUP BY point_id
        )
        SELECT start_ticks, NULL::text, NULL::numeric, NULL::bigint, NULL::boolean
        FROM coverage
        UNION ALL
        SELECT NULL, point_id, volume, sample_count, complete FROM totals
        ORDER BY 1 NULLS LAST;
        """;
}
