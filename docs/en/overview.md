# Verik: verifiable digital objects

Verik issues, transfers, revokes, exports and verifies digital certificates. A certificate is a signed
`vdo-object-v1` with an append-only history of signed events: `issue`, zero or more `transfer` events and
an optional terminal `revoke`. Each object has exactly one authoritative register, chosen when it is issued.
The core does not require a coin, a cryptocurrency address or a block confirmation.

## Why it is useful

The signed object and hash-linked history make later edits detectable. Rules for actors, ownership, sequence,
competing transfers and revocation are checked by the selected register, rather than only by the calling
application. Export preserves the object, complete history, head and register receipts in a signed
`vdo-proof-v1` file.

The proof can be checked without the service, register process or network by using `vdo verify` and an explicit
local trust archive. A successful result is `VALID_AS_EXPORTED`: it describes the exported history, not the
current register state, the truth of business claims or the correctness of an external document's contents.
An optional payload check compares the external file's exact bytes and size with the object's signed binding.
Untrusted proof JSON is bounded to 16 MiB, 64 levels, 65,536 UTF-16 code units per string or property name and
10,000 items per array, with additional limits for histories, receipts and signatures. Resource failures use stable
result codes. Key ordering and whitespace are canonically irrelevant and remain valid, while duplicate keys,
non-canonical protocol integer tokens and changed Unicode values are rejected. The deterministic adversarial suite
applies structural, semantic and cross-profile mutations to every golden profile without network access.

[Key rotation and compromise](keys.md) documents deterministic historical verification across key generations,
including `compromised_from` in trust archive v2. This does not claim production-mature key distribution, HSM
integration, online revocation checking or issuer rotation in register adapters' write path. The
[executable threat model](threat-model.md) maps concrete attacks to verdict codes and the exact tests that prove each
claimed defence, and lists the remaining trust and availability boundaries.

## Architecture in plain words

- **`Vdo.Core`** defines the strict, versioned object, event, proof and receipt models. It canonicalises JSON,
  computes hashes and replays history.
- **`Vdo.Crypto`** signs and verifies objects, events, receipts and proofs, and applies key roles and validity
  periods from the trust archive. An embedded public key is not trusted merely because it is present.
- **The register abstraction** gives every adapter the same operations for issue, transfer, revoke, reads,
  receipts and replay. The shared conformance suite applies the same ownership, idempotency and concurrency
  rules to each adapter.
- **`Vdo.Service`** exposes the local v1 HTTP API and creates signed exports. **`Vdo.Cli`** performs the separate
  offline verification. **`Vdo.Demo`** drives those real components with synthetic identities and keys.

## What each register proves

| Adapter | What is proven | What is not proven |
|---|---|---|
| **Memory** | The exported history and test receipt satisfy the in-process reference implementation and its signed test profile. | Persistence, an external register operator or a production deployment. Restarting loses the register. |
| **PostgreSQL** | The trusted register operator signed that the head was observed after a serializable, committed SQL write. The adapter checks signatures and history; database constraints and functions protect atomic, append-only writes from the application role. | Decentralised consensus, independent multi-party verification or protection from an administrator who can replace both the database and receipt-signing key. Offline verification cannot re-measure the database's actual isolation. |
| **ScooterCoin** | An anchor receipt binds an event hash to a transaction and, when inclusion material is present, to a block header through a Merkle branch. The simulator's separate client-validated transfer profile also binds object outputs, owners and spending history. A real local node currently supports only the anchor profile. | Current best-chain membership, current ownership from an anchor alone, business-claim truth or permanent finality. Real-node object-output transfers are not enabled; simulator results do not prove real-node consensus or policy. |
| **Fabric** | Offline checks establish that the transaction is VALID in the hash-bound block and that configured MSP attestations satisfy the selected endorsement and commit policies. The simulator tests adapter logic, receipts and offline checks. | Organisational independence, current register state, off-chain truth or acceptance by a real Fabric network. The documented development environment has not run the Docker/live-network tests. |

“Final” therefore has an adapter-specific meaning: immediate test commit in memory, committed SQL transaction,
configured confirmation depth in ScooterCoin, or a validated committed block under the configured Fabric policy.
None of these turns offline verification into a current-state query.

Start with the [executable CLI and service API tutorial](tutorial.md) for a clean-checkout, verified end-to-end flow,
and use the [v1 API reference](api.md) for exact routes, schemas, status codes and stable errors. Continue with
[PostgreSQL load, concurrency and recovery evidence](postgresql.md),
[ScooterCoin anchoring and measured results](scootercoin.md), or learn how
[PostgreSQL event batches can be anchored without changing their authoritative register](sql-anchoring.md). You can also
run the [local demo walkthrough](demo.md). The detailed normative model remains in the Swedish
[architecture specification](../arkitektur.md); the normative English export format is specified in
[`vdo-proof-v1`](spec/vdo-proof-v1.md), and the implemented command and trust profiles are documented in
[offline verification](../drift/offlineverifiering.md).
