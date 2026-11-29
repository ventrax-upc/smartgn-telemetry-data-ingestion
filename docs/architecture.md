# Telemetry processing and recovery

Telemetry validates the MQTT 5 payload and checks the device association with Installation. It then writes an inbox entry to its own PostgreSQL database and sends PUBACK after PostgreSQL commits. Invalid payloads, unauthorized devices and identity conflicts are audited in logs and consumed. Dependency and capacity failures leave the delivery unacknowledged and trigger reconnect. MQTTnet automatic acknowledgments are disabled in the receive callback.

| Transition | Recovery |
| --- | --- |
| MQTT received and PostgreSQL has not committed | No PUBACK. The subscriber resumes its broker session subject to its expiry and queue limits. |
| PostgreSQL committed and PUBACK was lost | The unique pair `deviceId, eventId` and normalized payload fingerprint absorb retransmission. A different payload using the same pair is rejected and logged. |
| Pending InfluxDB write | A worker reserves the row with `FOR UPDATE SKIP LOCKED`. It saves the point using the stored slot and advances the row to the HTTP stage. A crash after InfluxDB commits causes the same point to be written again. |
| Pending HTTP delivery | A separate worker sends authenticated `TelemetryProcessed` over HTTP. Timeouts, circuit breaker and bounded backoff regulate retries. |
| Alerting committed and the HTTP response or local commit was lost | Alerting recognizes the same device and event via its transactional receipt. A successful repeat lets Telemetry finish the row. |
| Stage retries exhausted | The row remains in PostgreSQL with its stage and error. After correcting the cause, an operator runs `SELECT telemetry_requeue('device-id', 'event-id');` on the Telemetry database. The function resets retries in the same stage. |

The row lock is released by commit, rollback or connection loss. The HTTP receiver uses PostgreSQL to commit the receipt, matching alerts and notification intents together. PostgreSQL cannot make an atomic transaction with InfluxDB or HTTP. The workers recover across those boundaries with stable identities.

InfluxDB points store `deviceId` as a tag and `eventId` as a field. The point key is the measurement, tag set and timestamp. `pointSlot` defaults to 0 and increments per device only when multiple events have the same original timestamp. Ingestion allocates the slot under a device-scoped lock and reuses it on retries. It stores the original timestamp with nanosecond precision and the sequence as a field. Queries accept event IDs stored as fields or tags and deduplicate by device and event ID. The configured InfluxDB retention governs raw readings. The PostgreSQL ledger tracks fingerprints for events processed by ingestion.

PostgreSQL stores versioned device associations and UTC hourly and daily
consumption summaries for the last 12 calendar months. Detailed raw readings
and counter samples are available for 30 days. The summaries retain boundary
counters, increments, counts and coverage without storing detailed sensor
payloads. Ingestion updates a summary in the same PostgreSQL transaction as
its processing stage. Counter resets and ownership version boundaries are
accounted for independently. A late sample whose interior position can no
longer be reconstructed marks that summary incomplete. The historical query
reports the available start and refuses to present an incomplete period as
fully covered.

If a local association is missing, Telemetry requests the exact confirmed
version and validity interval from Installation. It retries processing when
the required ownership evidence is unavailable.

The local default cap is 4,000,000 unfinished rows, including quarantine. 5,000 devices each buffering 360 readings represent 1.8 million readings. An hour at 500 events/s represents 1.8 million and an hour at 1,000 events/s represents 3.6 million. The cap is a row budget for such a backlog. Disk sizing also needs measured payload, index, WAL and replica overhead. Completed rows retain the identity, fingerprint and slot for deduplication and release the JSON payload. Plan and monitor storage for the long-lived ledger before sustained deployment. At the cap a new event is backpressured without evicting an older row. Gauges `telemetry.pending`, `telemetry.quarantined` and `telemetry.capacity` refresh every 30 seconds. Logs warn at 80% occupancy or whenever quarantined rows exist. Connect the meter and warnings to the deployment's monitoring system.

The device's persistent buffer target is 360 readings per device. The MQTT broker's finite session queue is a separate buffer. Neither guarantees retention through broker node loss or full queues. In the local profile EMQX 5.8 uses a stable non-shared subscriber ID with a default session expiry of 86,400 seconds. A device still receives its QoS 1 PUBACK from EMQX independently of Telemetry's receipt. End-to-end device acknowledgments and broker disk durability need separate validation.

To exercise shared subscriptions, set the MQTT topic to `$share/telemetry/smartgn/devices/+/telemetry` for each subscriber and give each replica a distinct, stable client ID. Stop the ordinary subscriber before exercising the group. Do not re-use an existing client ID for a different topic while its session is present. Distribution and broker queuing depend on the broker version and configuration. Shared subscriptions do not imply global ordering or affinity. Latest storage reads use measurement time and sequence for equal times.

Local settings include `TELEMETRY_DB`, `TELEMETRY_PENDING_CAPACITY`, `TELEMETRY_MAX_ATTEMPTS`, `TELEMETRY_INFLUX_WORKERS`, `TELEMETRY_ALERTING_WORKERS`, `MQTT_CLIENT_ID`, `MQTT_TOPIC` and `MQTT_SESSION_EXPIRY_SECONDS`. The optional PostgreSQL regression test runs with `TELEMETRY_TEST_DB` pointing to a disposable PostgreSQL database. It creates and removes an isolated schema.
