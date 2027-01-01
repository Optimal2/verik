# PostgreSQL register: measured load, concurrency and recovery

## Scope and how to run

The PostgreSQL adapter tests use a throwaway local cluster on `127.0.0.1` and synthetic objects, events, identities and keys only. The quick gate includes reduced load and query-plan variants. Run the full variants explicitly:

```powershell
pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb -MedPostgres -MedPostgresLast
```

`-MedPostgresLast` implies `-MedPostgres`. Without that switch, tests with trait `KraverPostgresLast=true` are excluded. With the switch, the heavy tests run in a separate adapter invocation after all ordinary test modules have finished, so their load does not compete with other clusters' `initdb` operations. `VDO_POSTGRES_LOAD_RESULTS` can direct JSON-lines measurements to a local scratch file.

## Measured long run

The reference measurement was made on 2026-12-08 using local PostgreSQL 18.7 and .NET SDK 10.0.404 on Windows 10 Pro, an AMD Ryzen Threadripper 1920X and approximately 64 GiB RAM. The loopback-only test cluster used `fsync=off`, `synchronous_commit=off` and `full_page_writes=off`; this is deliberately a test configuration, not production guidance.

| Measurement | Result |
|---|---:|
| Objects | 200 |
| Events | 2,000 (one issue and nine transfers per object) |
| Concurrent workers | 32 |
| Total write phase | 161.380 s |
| Write throughput | 12.39 events/s |
| p50 latency | 2,428.295 ms |
| p95 latency | 3,788.186 ms |
| p99 latency | 4,173.455 ms |
| New PostgreSQL deadlocks | 0 |
| Query-plan fixture | 200,000 events seeded in 30.647 s |

Latency covers an entire adapter call, including validation, reads, lock waiting and commit. Throughput covers only the write phase, not the subsequent replay and receipt-signature checks. Percentiles use nearest rank. Global replay ordering intentionally serialises writes, so these latencies include queueing and are not individual SQL statement timings.

These are one-workstation measurements, not a capacity guarantee. Hardware, storage, database settings and competing work change the numbers. The deterministic assertions concern counts, hashes, histories, error codes and query plans, never a timing threshold.

## Guarantees established by tests

- **One winner for one head.** Thirty-two clients transfer the same head concurrently. Exactly one commits as `final`; all other 31 return `conflicting_transfer` with the winner as actual head. Object sequences are exactly 0 and 1, and global replay positions 1 and 2 have neither gaps nor duplicates.
- **Concurrent independent histories.** The long run appends 2,000 events over 200 objects with 32 workers. Every history replays to its final head. Every stored receipt has canonical bytes, a valid hash and a valid synthetic test signature. The database deadlock counter does not increase. The quick variant performs the same checks for 200 events over 20 objects.
- **Isolation and locks.** A transaction hook observes `serializable` and an exclusive advisory lock before commit. A direct write-function call under `READ COMMITTED` is rejected with `VDO01`, so lowering the requirement fails the test. The stored function uses `SELECT ... FOR UPDATE` and a conditional head update. The adapter also holds the advisory lock at session level from before `BEGIN` until the transaction has ended.
- **Bounded serialization/deadlock retry.** Injected SQLSTATE `40001` and `40P01` use a new serializable transaction with the same idempotency key, request hash and signed receipt. Exactly one event remains. Exhaustion returns `register_unavailable` with no partial rows.
- **Killed connection.** A real `pg_terminate_backend` after function writes but before commit returns `register_unavailable`, leaves no partial event, idempotency row or receipt, and an exact retry commits once. An uncertain outcome is resolved through the idempotency key before any new write.
- **Statement timeout.** A real PostgreSQL `statement_timeout` produces `57014`, maps to `register_unavailable`, leaves no partial write and permits an exact idempotent retry without a duplicate.
- **Commit acknowledgement.** A synthetic client timeout after commit is resolved through `vdo_get_idempotent_result`; the caller receives the original committed result and no second event is written.
- **Restart.** Acknowledged issue and transfer events survive a `pg_ctl` restart. An unacknowledged event killed before commit is wholly absent afterwards. Its exact retry then adds one complete event.
- **Migration.** A database containing only the first schema migration receives a valid synthetic issue. Applying the current migrations preserves its object, event, idempotency row and receipt, after which the adapter reads and idempotently replays it. Reapplying current migrations changes neither data nor migration timestamps. Schema dumps differ only in PostgreSQL 18's deliberately random `\restrict`/`\unrestrict` tokens, which the comparison normalises.
- **Logical backup and restore.** A `pg_dump`/`pg_restore` cycle into a fresh empty database yields a byte-identical deterministic `vdo-proof-v1` export. Repeating the transferred request returns its original result without another event.
- **Hot query paths.** At 200,000 events, the head lookup on `(object_id, register_network)` and history read on `(object_id) ORDER BY sequence` both use `Index Scan`, with no `Seq Scan`. The quick variant checks the same plans at 2,000 events. Existing primary/unique indexes are sufficient; no index or migration was added.
- **Network-local replay paging.** Events from another register network do not consume a page's limit or move its cursor. Filtering occurs before `LIMIT`, and the next-page check starts after the last returned register sequence. Interleaved writes in two networks therefore produce every event in the selected network exactly once.
- **Anchor coverage before broadcast.** Before processing persisted batches, the anchorer rejects any same-network event at or below the greatest batched register sequence that is absent from every batch. An application-role insert cannot silently leave an earlier event unanchored while a later batch advances.

## Defects found and fixed

1. **Backend termination and statement timeout were misclassified.** SQLSTATE `57P01` and `57014` previously became `internal`. That suggested a non-transient fault, and `57P01` did not trigger an idempotent lookup of a potentially committed result. Both now map to `register_unavailable`; the write path first tries to resolve the original result. Tests cover rollback, lookup and duplicate prevention.
2. **Independent concurrent writes could exhaust retries.** The transactional advisory lock could be acquired after the serializable snapshot had been established. Waiting writers could repeatedly receive `40001`; even independent issues could exhaust the default four attempts. The adapter now acquires the same advisory lock at session level before `BEGIN`, so the snapshot is taken after the wait. The stored function's transaction lock and serializable requirement remain unchanged. The 32-client head race and independent-object load test are regression coverage.
3. **Cross-network replay paging omitted events.** `vdo_replay` applied its global limit before the adapter filtered by register network, and the next-page probe advanced by the number of returned rows rather than their actual positions. With interleaved networks, a page could be empty and later events in the requested network were never returned. `Replay_filters_before_limit_and_pages_by_actual_cursor_across_networks` reproduces the omission; the query now filters before `LIMIT` and resumes after the last returned register sequence.
4. **Persisted anchor batches lacked a skipped-event check.** Direct table access granted to the anchoring application role could introduce a later planned batch while an earlier same-network event remained outside every batch. The runner did not explicitly reject that incomplete coverage as `invalid_event` before chain processing. `Application_role_cannot_plan_a_batch_that_skips_an_earlier_event` now proves rejection before broadcast or receipt creation; the runner checks coverage against all persisted batch-event rows first.

No serialised format version, database table or migration file changed.

## What is not proven

- **Multi-node PostgreSQL:** all tests use one local instance.
- **Replication failover:** replication lag, promotion, lost replicas and split brain are outside scope.
- **Physical crash durability:** the restart is controlled. The test settings do not establish survival of power loss, OS crashes or storage loss.
- **A hostile DBA:** a superuser or owner controller can replace data, functions and signing keys. Hashes and receipts can aid detection but do not prevent that control.
- **Production cryptography or capacity:** the deterministic synthetic signature provider is test-only and does not measure HSM, key storage or production cryptographic performance.
- **A complete operational backup policy:** role provisioning, encryption, off-site storage, retention and recovery-time objectives remain separate operational controls.

See the [overview](overview.md) for the adapter's place in offline verification, and the [Swedish operational note](../drift/postgresql-last.md) for the corresponding runbook details.
