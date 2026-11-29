CREATE TABLE IF NOT EXISTS telemetry_association (
    device_id text NOT NULL,
    association_version bigint NOT NULL,
    account_id text NOT NULL,
    property_id text NOT NULL,
    point_id text NOT NULL,
    valid_from bigint NOT NULL,
    valid_to bigint,
    PRIMARY KEY (device_id, association_version)
);
CREATE INDEX IF NOT EXISTS telemetry_association_point
    ON telemetry_association (account_id, point_id);

CREATE TABLE IF NOT EXISTS telemetry_association_import (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton)
);

CREATE TABLE IF NOT EXISTS telemetry_history_start (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    start_ticks bigint NOT NULL
);
INSERT INTO telemetry_history_start(start_ticks)
VALUES (621355968000000000 + (extract(epoch FROM now()) * 10000000)::bigint)
ON CONFLICT DO NOTHING;

CREATE TABLE IF NOT EXISTS telemetry_counter_sample (
    device_id text NOT NULL,
    association_version bigint NOT NULL,
    measured_ticks bigint NOT NULL,
    sequence_number bigint NOT NULL,
    point_slot integer NOT NULL,
    volume numeric NOT NULL,
    PRIMARY KEY (device_id, association_version, measured_ticks, sequence_number, point_slot)
);
CREATE INDEX IF NOT EXISTS telemetry_counter_sample_expiration
    ON telemetry_counter_sample (measured_ticks);

CREATE TABLE IF NOT EXISTS telemetry_consumption_summary (
    device_id text NOT NULL,
    association_version bigint NOT NULL,
    daily boolean NOT NULL,
    bucket_ticks bigint NOT NULL,
    first_ticks bigint NOT NULL,
    first_sequence bigint NOT NULL,
    first_slot integer NOT NULL,
    first_volume numeric NOT NULL,
    last_ticks bigint NOT NULL,
    last_sequence bigint NOT NULL,
    last_slot integer NOT NULL,
    last_volume numeric NOT NULL,
    increase numeric NOT NULL,
    sample_count bigint NOT NULL,
    complete boolean NOT NULL,
    PRIMARY KEY (device_id, association_version, daily, bucket_ticks)
);
CREATE INDEX IF NOT EXISTS telemetry_consumption_summary_expiration
    ON telemetry_consumption_summary (bucket_ticks);

-- One writer per device for both the association validity and the affected buckets.
CREATE OR REPLACE FUNCTION telemetry_record_counter(
    target_device text, target_version bigint, measured bigint, seq bigint,
    slot integer, counter numeric, detail_cutoff bigint, summary_cutoff bigint)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    hour_size constant bigint := 36000000000;
    day_size constant bigint := 864000000000;
    hour_start bigint := measured / hour_size * hour_size;
    day_start bigint := measured / day_size * day_size;
    current_hour telemetry_consumption_summary%ROWTYPE;
    previous_volume numeric;
    next_volume numeric;
BEGIN
    IF measured < summary_cutoff THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended(target_device, 391042004));

    IF NOT EXISTS (
        SELECT 1 FROM telemetry_association
        WHERE device_id = target_device AND association_version = target_version
          AND valid_from <= measured AND (valid_to IS NULL OR measured < valid_to)
    ) THEN RETURN; END IF;

    SELECT * INTO current_hour
    FROM telemetry_consumption_summary
    WHERE (device_id, association_version, daily, bucket_ticks) =
          (target_device, target_version, false, hour_start);

    IF FOUND THEN
        IF (measured, seq, slot) < (current_hour.first_ticks, current_hour.first_sequence, current_hour.first_slot) THEN
            next_volume := current_hour.first_volume;
            current_hour.first_ticks := measured;
            current_hour.first_sequence := seq;
            current_hour.first_slot := slot;
            current_hour.first_volume := counter;
        ELSIF (measured, seq, slot) > (current_hour.last_ticks, current_hour.last_sequence, current_hour.last_slot) THEN
            previous_volume := current_hour.last_volume;
            current_hour.last_ticks := measured;
            current_hour.last_sequence := seq;
            current_hour.last_slot := slot;
            current_hour.last_volume := counter;
        ELSIF current_hour.sample_count = 2 THEN
            previous_volume := current_hour.first_volume;
            next_volume := current_hour.last_volume;
        ELSIF hour_start >= detail_cutoff THEN
            SELECT volume INTO previous_volume FROM telemetry_counter_sample
            WHERE device_id = target_device AND association_version = target_version
              AND measured_ticks >= hour_start
              AND (measured_ticks, sequence_number, point_slot) < (measured, seq, slot)
            ORDER BY measured_ticks DESC, sequence_number DESC, point_slot DESC LIMIT 1;

            SELECT volume INTO next_volume FROM telemetry_counter_sample
            WHERE device_id = target_device AND association_version = target_version
              AND measured_ticks < hour_start + hour_size
              AND (measured_ticks, sequence_number, point_slot) > (measured, seq, slot)
            ORDER BY measured_ticks, sequence_number, point_slot LIMIT 1;
            current_hour.complete := current_hour.complete AND previous_volume IS NOT NULL AND next_volume IS NOT NULL;
        ELSE
            -- The order of retired interior points cannot be reconstructed from a summary.
            current_hour.complete := false;
        END IF;

        current_hour.increase := current_hour.increase
            + greatest(0, counter - previous_volume)
            + greatest(0, next_volume - counter)
            - greatest(0, next_volume - previous_volume);
        current_hour.sample_count := current_hour.sample_count + 1;
    ELSE
        current_hour := ROW(target_device, target_version, false, hour_start,
            measured, seq, slot, counter, measured, seq, slot, counter, 0, 1, true);
    END IF;

    IF measured >= detail_cutoff THEN
        INSERT INTO telemetry_counter_sample
        VALUES (target_device, target_version, measured, seq, slot, counter);
    END IF;

    INSERT INTO telemetry_consumption_summary SELECT (current_hour).*
    ON CONFLICT (device_id, association_version, daily, bucket_ticks) DO UPDATE SET
        first_ticks = EXCLUDED.first_ticks, first_sequence = EXCLUDED.first_sequence,
        first_slot = EXCLUDED.first_slot, first_volume = EXCLUDED.first_volume,
        last_ticks = EXCLUDED.last_ticks, last_sequence = EXCLUDED.last_sequence,
        last_slot = EXCLUDED.last_slot, last_volume = EXCLUDED.last_volume,
        increase = EXCLUDED.increase, sample_count = EXCLUDED.sample_count,
        complete = EXCLUDED.complete;

    INSERT INTO telemetry_consumption_summary
    SELECT target_device, target_version, true, day_start,
        (array_agg(first_ticks ORDER BY bucket_ticks))[1],
        (array_agg(first_sequence ORDER BY bucket_ticks))[1],
        (array_agg(first_slot ORDER BY bucket_ticks))[1],
        (array_agg(first_volume ORDER BY bucket_ticks))[1],
        (array_agg(last_ticks ORDER BY bucket_ticks DESC))[1],
        (array_agg(last_sequence ORDER BY bucket_ticks DESC))[1],
        (array_agg(last_slot ORDER BY bucket_ticks DESC))[1],
        (array_agg(last_volume ORDER BY bucket_ticks DESC))[1],
        sum(increase + greatest(0, first_volume - previous_last)), sum(sample_count), bool_and(complete)
    FROM (
        SELECT *, lag(last_volume) OVER (ORDER BY bucket_ticks) AS previous_last
        FROM telemetry_consumption_summary
        WHERE device_id = target_device AND association_version = target_version AND NOT daily
          AND bucket_ticks >= day_start AND bucket_ticks < day_start + day_size
    ) AS hours
    ON CONFLICT (device_id, association_version, daily, bucket_ticks) DO UPDATE SET
        first_ticks = EXCLUDED.first_ticks, first_sequence = EXCLUDED.first_sequence,
        first_slot = EXCLUDED.first_slot, first_volume = EXCLUDED.first_volume,
        last_ticks = EXCLUDED.last_ticks, last_sequence = EXCLUDED.last_sequence,
        last_slot = EXCLUDED.last_slot, last_volume = EXCLUDED.last_volume,
        increase = EXCLUDED.increase, sample_count = EXCLUDED.sample_count,
        complete = EXCLUDED.complete;
END;
$$;
