# PostgreSQL event batches anchored in ScooterCoin

## What this adds

PostgreSQL remains the system of record: it alone orders events, maintains the single head and rejects competing
transfers. Before this package, the SQL and ScooterCoin adapters were separate. The existing `ScooterCoinAnchor`
could commit one external head hash, but there was no persisted SQL event batching, crash recovery or per-event
inclusion export.

The anchoring component periodically reads unanchored events in global `register_sequence` order, computes a Merkle
root over their 32-byte event hashes and commits that root in **one** ScooterCoin transaction. The existing
`vdo-scootercoin-anchor-v1` nulldata payload is reused unchanged. The Merkle combination is double SHA-256, with the
last node duplicated at odd levels.

Compared with PostgreSQL alone, this adds an externally anchored, hash-bound checkpoint for an ordered event range.
It does not make ScooterCoin authoritative and does not remove the need to trust the SQL operator's receipt key.

## Persistence and recovery

Migration `003_scootercoin_anchoring.sql` adds the batch, ordered batch-event, observation, funding-state and signed
receipt records. It is forward-only and is applied once by the checksummed migration runner. Batch identity, range,
root and an already persisted transaction cannot be replaced.

One active batch per installation is processed under a PostgreSQL advisory lock. The exact raw transaction and txid
are persisted before the first broadcast. After a crash, the component looks up that txid before broadcasting and
only ever resubmits the same bytes. A planned batch cannot be skipped, and events appended concurrently are left for
the next batch. Before any persisted batch is processed, the component also verifies that no same-network event at
or below the greatest batched register sequence is absent from every batch. This rejects a directly inserted later
batch that would otherwise leave an earlier event unanchored.

States are `planned`, `broadcast`, `pending`, `final`, `reorged` and `dropped`:

- pending transactions are observed again until the configured confirmation depth is reached. The in-process
  simulator backend has no other block producer, so it mines one block per observation of a confirmed anchor that is
  still below the configured depth and stops at that depth; a real node is never asked to mine;
- a final batch that loses active depth is marked `reorged` and reports the existing `reorged` error before the same
  transaction can return through pending to final with a new block inclusion;
- an unknown dropped transaction records `dropped`, reports `transaction_dropped`, and rebroadcasts the same raw
  transaction on the next run;
- a conflicting or invalid resubmission reports `register_unavailable`; no replacement anchor is constructed.

An older exported proof remains a statement about its export-time observation even if a later reorg occurs.

## Optional proof receipts

The `vdo-proof-v1` structure is unchanged. Its existing `receipts` collection already permits complementary anchor
receipts. Each event in a currently final batch may therefore add a signed receipt with the new, explicit protocol
version `vdo-postgresql-scootercoin-anchor-v1`.

That receipt binds the event hash and object history position to its batch Merkle branch and root, then to the raw
transaction, txid, nulldata output, transaction Merkle branch and block header. The offline CLI verifies both Merkle
levels, the exact commitment, header hash, receipt signatures and trust archive without PostgreSQL or a chain.

A successful result proves that the batch root existed in the declared block header **at export time**. It does not
prove current best-chain membership, permanent finality, current ownership or business-claim truth. The separate
final authoritative SQL receipt is still required. A proof has at most 256 receipts; when history is too large for
all optional anchors, older anchors are omitted and the highest event sequences are retained. Existing proofs and golden vectors remain byte-identical; new
vectors and their separate synthetic trust archive are under `test-vectors/offline/postgresql-anchored/`.

## Service configuration

Anchoring is disabled by default. The smallest local simulator configuration is:

```text
Register:Adapter=postgresql
Register:PostgreSql:Anchoring:Enabled=true
Register:PostgreSql:Anchoring:Backend=simulator
Register:PostgreSql:Anchoring:PrivateKeyPath=<local-synthetic-anchor-key>
```

The anchor key is separate from the SQL receipt key and must have the `register` role for `scootercoin-simnet` in the
trust archive. With anchoring enabled, `--dev-keys` generates `anchor.private.json` and that synthetic trust entry.
Never commit private keys or credentials.

`Backend=rpc` requires the complete, explicit existing `Register:ScooterCoinRpc` profile. There is no default
endpoint, main-net path or fallback from RPC to the simulator. Database migration remains a separate administrator
action. See the Swedish [service configuration](../drift/tjanstekonfiguration.md) and
[operational guide](../drift/postgresql-ankring.md) for all keys and recovery details.

## Cost model and limits

- One chain transaction is used per batch, not per event. Batches contain 1–10,000 events; the default is 1,000.
- Larger batches reduce transaction count but increase receipt and branch data in exports.
- Processing one active batch at a time deliberately limits throughput and avoids competing funding outputs.
- The simulator has no persistent wallet or real consensus. Its results are not evidence of real-node policy.
  The RPC anchoring path has not been live-tested in this package.
- A malicious database administrator can still replace both the database and SQL signing key. Anchoring supplies an
  external hash reference for detection against previously trusted roots; it does not prevent replacement.

## Offline demo

The [local demo walkthrough](demo.md#guided-sql-batch-anchoring-flow) exposes the complete create → append → batch →
anchor → export → verify → tamper sequence at `/?lang=en#sql-anchoring`. It reuses the production Merkle and batch
anchor code and the real offline CLI, but explicitly substitutes an in-memory SQL event log and the in-process chain
simulator. It therefore demonstrates the proof links and tamper detection without claiming a real PostgreSQL write,
real-node consensus or current best-chain membership.

## Validation

```powershell
pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb -MedPostgres -MedScooterCoinSim
```

The suite uses only a temporary loopback PostgreSQL cluster, generated synthetic keys and the in-process simulator.
It covers batch sizes 1, 2, 3, odd and large, finality, crashes around broadcast, reorg, dropped-transaction
rebroadcast, concurrent appends, HTTP proof export and correctly re-signed branch/root/txid tampering in both offline
CLI execution modes.
