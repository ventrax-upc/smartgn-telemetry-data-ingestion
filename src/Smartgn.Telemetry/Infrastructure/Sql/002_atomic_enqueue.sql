CREATE OR REPLACE FUNCTION telemetry_enqueue(
    target_device text, target_event text, target_ticks bigint,
    target_fingerprint bytea, target_payload jsonb, capacity_limit integer)
RETURNS text LANGUAGE plpgsql AS $$
DECLARE
    existing_fingerprint bytea;
BEGIN
    -- Acquire the ledger-wide gate before device locks in both single and multi-entry commits.
    PERFORM pg_advisory_xact_lock(391042003);
    PERFORM pg_advisory_xact_lock(hashtextextended(target_device, 391042002));

    SELECT fingerprint INTO existing_fingerprint
    FROM telemetry_processing WHERE device_id = target_device AND event_id = target_event;
    IF FOUND THEN
        RETURN CASE WHEN existing_fingerprint = target_fingerprint THEN 'duplicate' ELSE 'conflict' END;
    END IF;

    UPDATE telemetry_capacity SET unfinished = unfinished + 1 WHERE unfinished < capacity_limit;
    IF NOT FOUND THEN
        RETURN 'full';
    END IF;

    INSERT INTO telemetry_processing(device_id, event_id, measured_ticks, point_slot, fingerprint, payload)
    VALUES (target_device, target_event, target_ticks, COALESCE((SELECT max(point_slot) + 1
        FROM telemetry_processing WHERE device_id = target_device AND measured_ticks = target_ticks), 0),
        target_fingerprint, target_payload);
    RETURN 'accepted';
END;
$$;
