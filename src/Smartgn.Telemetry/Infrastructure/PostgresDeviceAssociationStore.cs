using Npgsql;
using Smartgn.Telemetry.Application;
using Smartgn.Telemetry.Domain;

namespace Smartgn.Telemetry.Infrastructure;

public sealed class PostgresDeviceAssociationStore(
    NpgsqlDataSource database,
    InfluxDeviceAssociationStore legacy,
    InstallationAuthorizationClient? authority = null) : IDeviceAssociationStore
{
    private const string Insert = """
        INSERT INTO telemetry_association
        VALUES (@device, @version, @account, @property, @point, @valid_from, @valid_to)
        ON CONFLICT (device_id, association_version)
        """;
    private const string Columns = """
        SELECT device_id, association_version, account_id, property_id, point_id, valid_from, valid_to
        FROM telemetry_association
        """;

    public async Task SaveAsync(DeviceAssociation association, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var gate = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@device, 391042004))", connection, transaction);
        gate.Parameters.AddWithValue("device", association.DeviceId);
        await gate.ExecuteNonQueryAsync(cancellationToken);

        await WriteAsync(connection, transaction, association, """
            DO UPDATE SET valid_to = COALESCE(LEAST(telemetry_association.valid_to, EXCLUDED.valid_to),
                telemetry_association.valid_to, EXCLUDED.valid_to)
            WHERE telemetry_association.account_id = EXCLUDED.account_id
              AND telemetry_association.property_id = EXCLUDED.property_id
              AND telemetry_association.point_id = EXCLUDED.point_id
              AND telemetry_association.valid_from = EXCLUDED.valid_from
            """, cancellationToken, requireWrite: true);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<DeviceAssociation?> FindAsync(
        string deviceId, long version, CancellationToken cancellationToken = default)
    {
        var current = await FindStoredAsync(deviceId, version, cancellationToken);
        if (current is not null) return current;

        await ImportOneAsync(deviceId, version, cancellationToken);
        return await FindStoredAsync(deviceId, version, cancellationToken);
    }

    private async Task<DeviceAssociation?> FindStoredAsync(
        string deviceId, long version, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Columns +
            "\nWHERE device_id = @device AND association_version = @version");
        command.Parameters.AddWithValue("device", deviceId);
        command.Parameters.AddWithValue("version", version);
        return (await ReadAsync(command, cancellationToken)).SingleOrDefault();
    }

    public async Task<IReadOnlyList<DeviceAssociation>> FindByPointIdsAsync(
        IReadOnlyCollection<string> pointIds, CancellationToken cancellationToken = default)
    {
        await ImportLegacyAsync(cancellationToken);
        await using var command = database.CreateCommand(Columns + "\nWHERE point_id = ANY(@points)");
        command.Parameters.AddWithValue("points", pointIds.ToArray());
        return await ReadAsync(command, cancellationToken);
    }

    public async Task ImportLegacyAsync(CancellationToken cancellationToken)
    {
        await using var status = database.CreateCommand("SELECT EXISTS (SELECT 1 FROM telemetry_association_import)");
        if ((bool)(await status.ExecuteScalarAsync(cancellationToken))!) return;

        var existing = await legacy.GetLegacyAssociationsAsync(cancellationToken);
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var association in existing.OrderBy(a => a.DeviceId).ThenBy(a => a.Version))
        {
            await WriteAsync(connection, transaction, association, "DO NOTHING", cancellationToken);
        }
        await using var mark = new NpgsqlCommand(
            "INSERT INTO telemetry_association_import DEFAULT VALUES ON CONFLICT DO NOTHING", connection, transaction);
        await mark.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task ImportOneAsync(
        string deviceId, long version, CancellationToken cancellationToken)
    {
        if (authority is not null &&
            await authority.ReadAssociationAsync(deviceId, version, cancellationToken) is { } confirmed)
        {
            await using var authoritativeConnection = await database.OpenConnectionAsync(cancellationToken);
            await WriteAsync(authoritativeConnection, null, confirmed, "DO NOTHING", cancellationToken);
            return;
        }
        await using var status = database.CreateCommand("SELECT EXISTS (SELECT 1 FROM telemetry_association_import)");
        if ((bool)(await status.ExecuteScalarAsync(cancellationToken))!) return;

        var association = await legacy.FindAsync(deviceId, version, cancellationToken);
        if (association is not null)
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken);
            await WriteAsync(connection, null, association, "DO NOTHING", cancellationToken);
        }
    }

    private static async Task WriteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, DeviceAssociation association,
        string onConflict, CancellationToken cancellationToken, bool requireWrite = false)
    {
        await using var command = new NpgsqlCommand(Insert + "\n" + onConflict, connection, transaction);
        command.Parameters.AddWithValue("device", association.DeviceId);
        command.Parameters.AddWithValue("version", association.Version);
        command.Parameters.AddWithValue("account", association.AccountId);
        command.Parameters.AddWithValue("property", association.PropertyId);
        command.Parameters.AddWithValue("point", association.PointId);
        command.Parameters.AddWithValue("valid_from", MillisecondTicks(association.ValidFrom));
        command.Parameters.AddWithValue("valid_to", NpgsqlTypes.NpgsqlDbType.Bigint,
            association.ValidTo is { } validTo ? MillisecondTicks(validTo) : DBNull.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0 && requireWrite)
        {
            throw new InvalidOperationException("Existing association identity differs from the synchronized version.");
        }
    }

    private static long MillisecondTicks(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeMilliseconds(value.ToUnixTimeMilliseconds()).UtcTicks;

    private static async Task<IReadOnlyList<DeviceAssociation>> ReadAsync(
        NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<DeviceAssociation>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new DeviceAssociation(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), new DateTimeOffset(reader.GetInt64(5), TimeSpan.Zero),
                reader.IsDBNull(6) ? null : new DateTimeOffset(reader.GetInt64(6), TimeSpan.Zero)));
        }
        return result;
    }
}
