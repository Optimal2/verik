# Measured anchoring and verification performance

## Reproduce the measurement

Run the opt-in benchmark from the repository root:

```powershell
pwsh -NoProfile -File scripts/benchmark.ps1
```

The script builds the Release configuration, runs at `BelowNormal` process priority, limits .NET to four visible logical processors and four worker threads, prints a table, and writes `artifacts/benchmarks/performance.json`. That directory is ignored by Git. Use `-ResultPath <path>` to select another JSON file. The full benchmark is not part of `scripts/local-ci.ps1`; its separate smoke test uses at most eight synthetic events per batch.

All inputs are synthetic. Event signing uses Ed25519 with a precomputed event hash. Merkle measurements use the production double-SHA-256 implementation. Register measurements use pre-signed issue commands, so caller-side object/event signing is outside the register timer while register validation, replay, receipt signing and commit are inside it. The anchor timer includes transaction preparation, submission, one simulated block and observation, but not the separately measured Merkle root. C# offline verification reads and verifies the complete exported PostgreSQL-plus-anchor test vector on every iteration. The pyverify number starts a new Python process for every proof and therefore includes interpreter and package-import startup.

PostgreSQL is opt-in. Set `VDO_BENCHMARK_POSTGRES` to an existing, dedicated loopback database whose name starts with `vdo_benchmark`, then run the same command. The benchmark applies the repository migrations before timing any writes. It rejects non-loopback targets and other database names, and records a clean skip when no usable local database is supplied. No existing server is contacted by default.

## Reference run

The command used for this report was:

```powershell
pwsh -NoProfile -File scripts/benchmark.ps1 -ResultPath artifacts/benchmarks/performance-20261208.json
```

The run started at 2026-12-08 18:53:12 UTC and the measured workload completed in 13.081 seconds, including benchmark setup but not the preceding build. Numbers below are copied from that JSON result; they are means after warm-up, not timing assertions.

Machine and software, read from the local operating system and tools:

- **CPU:** AMD Ryzen Threadripper 1920X, 12 physical cores, 24 hardware threads, 3.5 GHz reported maximum clock.
- **RAM:** 68,611,059,712 bytes, approximately 63.9 GiB.
- **Disk for the worktree:** `AMD-RAID Array 1`, SSD, RAID bus, approximately 3 TB.
- **OS:** 64-bit Windows 10 Pro 10.0.19045.
- **Tools:** .NET SDK 10.0.404, .NET runtime 10.0.15, Python 3.12.9.

The four visible processors in the result JSON are the deliberate benchmark limit, not the machine's physical processor count.

### Cryptography

| Operation | Iterations | Mean per operation | Throughput |
|---|---:|---:|---:|
| Sign one event, Ed25519 | 1,000 | 0.477 ms | 2,095.875 operations/s |
| Verify one event, Ed25519 | 1,000 | 0.159 ms | 6,293.571 operations/s |

### Merkle batches and inclusion proofs

Root and branch means are per complete batch. Branch creation intentionally recomputes the tree. Inclusion-proof means and throughput are per single-event proof, not per event in the source batch.

| Operation | Events in batch | Iterations | Mean | Throughput |
|---|---:|---:|---:|---:|
| Compute Merkle root | 100 | 50 | 0.144 ms/batch | 695,091.265 events/s |
| Create inclusion branch | 100 | 50 | 0.141 ms/batch | 706,773.719 events/s |
| Verify inclusion proof | 100 | 50 | 0.011 ms/proof | 93,179.277 proofs/s |
| Compute Merkle root | 1,000 | 20 | 1.776 ms/batch | 563,128.064 events/s |
| Create inclusion branch | 1,000 | 20 | 1.511 ms/batch | 661,640.405 events/s |
| Verify inclusion proof | 1,000 | 20 | 0.014 ms/proof | 72,463.768 proofs/s |
| Compute Merkle root | 10,000 | 10 | 19.991 ms/batch | 500,225.101 events/s |
| Create inclusion branch | 10,000 | 10 | 18.870 ms/batch | 529,927.665 events/s |
| Verify inclusion proof | 10,000 | 10 | 0.034 ms/proof | 29,594.555 proofs/s |

### Register, simulated anchoring and offline verification

| Operation | Workload | Iterations | Mean | Throughput |
|---|---:|---:|---:|---:|
| Append to memory register | 1,000 events | 3 | 912.260 ms/batch | 1,096.179 events/s |
| Append to PostgreSQL | 100 events | — | Skipped: no dedicated local benchmark database supplied | — |
| Anchor in simulated ScooterCoin | 1,000 events | 20 | 0.206 ms/batch | 4,846,252.635 events/s |
| Verify exported proof, C# | 1 proof | 20 | 5.582 ms/proof | 179.138 proofs/s |
| Verify exported proof, pyverify CLI | 1 proof | 5 | 804.465 ms/proof | 1.243 proofs/s |

The simulator throughput is an in-process software cost only. It is not a claim that a chain can confirm millions of events per second.

## Three largest costs

The operations have different units, so batch latency and single-item latency must not be compared as though they were identical work.

1. **Memory append: 912.260 ms per 1,000 events, or 0.912 ms/event.** This is the largest measured core per-event cost. Signature verification, receipt signing, canonicalization, hashing and history validation are inherent to the current semantics. Repeated replay or allocation work may be reducible, but this run does not attribute the total to each internal step and no optimization claim is made.
2. **pyverify CLI: 804.465 ms/proof.** This is the largest single-proof wall-clock cost. A new interpreter and cryptography import per invocation are avoidable overhead and therefore fixable by a long-lived embedding or worker, but that would measure a different interface. The independent CLI boundary is deliberate here; this number is not the pure Python verification-algorithm cost.
3. **10,000-event Merkle root: 19.991 ms/batch, approximately 2.0 microseconds/event.** Double SHA-256 over every parent is inherent to the format. Allocation, encoding and tree-reuse costs are potentially fixable. In particular, standalone branch creation recomputes the tree; a safe shared-tree cache would need a broader lifecycle design and was not introduced in this measurement-only change.

No production implementation was changed, so there are no before/after optimization numbers.

## What these numbers do not say

- They are one sequential, below-normal-priority workstation run, not a concurrency test, sustained-load test or capacity guarantee. Other processes and thermal conditions can change the means substantially.
- The ScooterCoin result uses only the in-process simulator. No `scootercoind` or other real node was started, and no consensus, propagation, mining, confirmation-policy or network latency was measured.
- No network latency is included anywhere. The PostgreSQL row is skipped in this reference run, so it supplies no SQL throughput evidence; the separate [PostgreSQL load report](postgresql.md) covers concurrent SQL behavior.
- Register callers supply pre-signed issue commands. The register numbers do not include caller signing, request transport, HTTP handling or concurrent writers.
- Signing and direct event verification start with an already computed event hash. They do not include constructing the event or canonicalizing its complete model.
- Offline verification covers one synthetic exported proof shape with PostgreSQL and simulated-chain anchor receipts. It does not establish timings for every adapter, large histories, trust-archive sizes, HSM-backed keys or production key management.
- A valid offline result remains `VALID_AS_EXPORTED`; neither benchmark nor offline verification establishes current register state, current best-chain membership or business-claim truth.

The JSON schema records the exact iteration counts, warm-ups, elapsed times, skip reasons and workload definitions needed to compare another local run without treating timing as a deterministic test gate.
