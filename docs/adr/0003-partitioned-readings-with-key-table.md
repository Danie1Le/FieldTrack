# Readings are partitioned by day, with a separate key table enforcing uniqueness

Readings are stored in a table partitioned by day on Device time, but Postgres only allows a unique constraint on a partitioned table if it includes the partition key, so (Device, Boot, Sequence number) from ADR 0001 cannot be enforced there. An unpartitioned Reading key table holds that key plus Device time and a content hash. Each batch inserts keys with `ON CONFLICT DO NOTHING` and stores only the Readings whose key was new. A matching hash on conflict counts as an identical duplicate, and a different hash as a conflicting one. The hash is over the raw payload bytes, because a Device resends a Reading byte for byte (and MQTT redelivery is byte-identical), so a copy that differs in whitespace, field order or an ignored field counts as conflicting. Key rows older than 8 days by Device time may be deleted, because Readings that late are rejected anyway. Daily partitions are created 7 days ahead by an API background job rather than pg_partman, so the same code runs on local Postgres, Azure and Neon.

## Considered options

Measured in a spike (branch `prototype/telemetry-partitioning`, 2.16M Readings):

- **Device time in the primary key**: simple, but a re-sent Reading with a different Device time is stored twice, breaking "first copy wins".
- **Hash partitions on Device**: unique key works, but writes were about 3x slower and old data can't be dropped by date.
- **No partitioning**: simplest and fastest at demo scale, but loses dropping old data by partition and the spec's partitioning benchmark.

## Update 2026-12-30: old Reading keys are purged hourly (#232)

The API's maintenance job deletes Reading keys once their Device time is a day past the oldest that ingest accepts (7 days late, so 8 days). The two limits are tied in code, and both use the API's clock. It deletes 10,000 keys per transaction, for at most 10 minutes an hour.

- **B-tree index on Device time, not BRIN.** BRIN costs ingest almost nothing, but a range's minimum never rises when its rows are deleted. New keys refill the freed pages, so within weeks every range would look old and each purge would read the whole table. The B-tree costs ingest one more index entry per Reading. Keys arrive roughly in Device-time order, so that is an append to a cached page, and a late backfill lands on a few neighbouring pages.
- **What a purged key no longer refuses.** An exact resend carries the old Device time, so it is rejected as too late. A conflicting copy that reuses an old Boot and Sequence number with a recent Device time is stored as a new Reading once the old key is gone. Only a Device that breaks ADR 0001 sends one, for example by starting its Boot counter over.
- **Such a Device raises no Threshold or Geofence Alerts at first.** The purge leaves rule state alone, and that holds the last Reading each rule evaluated (ADR 0005). Threshold and Geofence rules skip the Device's new Readings until its Boot number passes the last one evaluated. Until then the Readings are stored and the Asset looks healthy, but these rules raise nothing, and an Alert of theirs that was Active does not clear. Offline rules keep no order and still work. The remedy is to start the Device above its earlier Boots, which `--first-boot clock` does for a simulated Device that its state file does not know. For any other Device, detach it and attach it again: that clears the Asset's rule state.
