# Verik threat model

## Scope and security claim

This model covers `vdo-object-v1`, signed event histories, `vdo-proof-v1`, trust archives, PostgreSQL register
writes and exports, ScooterCoin-style simulator receipts, and the local RPC client. It distinguishes offline proof
verification from online register operations. `VALID_AS_EXPORTED` is a historical verification result; it is not a
current-state, current-best-chain, business-truth, or availability claim.

Every defence in the tables below has an executable test. Tests use committed synthetic vectors, generated synthetic
keys, in-process fakes, or a throwaway local database. None requires a public chain, explorer, exchange, or other
external service. Simulator and fake-node results are not presented as real-node consensus evidence.

## Assets

- **Object content:** object identity, issuer and owner bindings, claims, optional payload digest and size, and the
  authoritative register binding.
- **History:** event order, actor and recipient, predecessor hashes, revocation state, and the declared head.
- **Proofs:** proof identity, embedded object and complete history, receipts, exporter identity, proof hash, and proof
  signature.
- **Signing keys and policy:** issuer, owner, register, and exporter keys; their roles, networks, validity intervals,
  successor links, and compromise times in the explicitly supplied trust archive.
- **Register history and receipts:** committed SQL rows, global register order, idempotency records, signed receipts,
  and their object/event/head bindings.
- **Anchor transactions:** raw transaction bytes, txid, event or SQL-batch commitment, output index, block header,
  Merkle branches, observed depth and tip, and chain/genesis identity.
- **External payload bytes:** bytes optionally supplied for comparison with the signed payload digest and size.

## Actors and trust boundaries

- **Issuer:** signs issue and revoke events. The issuer is trusted to make issuance decisions while its key is
  authorised; the verifier does not judge whether the business claims are true.
- **Owner:** signs transfers while it is the current owner. Possession of an owner key is the ownership credential.
- **Exporter:** signs the exported proof. This authenticates the export but cannot repair an inconsistent history or
  receipt.
- **Verifier:** supplies proof, trust archive, optional payload and, for Fabric, MSP material. Offline verification
  must not use a network, register process, implicit trust store, or wall-clock reading.
- **Register operator:** operates the authoritative register and controls its receipt-signing key. PostgreSQL offline
  verification validates the operator's signed attestation, not database isolation independently.
- **Node operator / RPC peer:** supplies chain and transaction observations. The local client checks chain identity,
  transaction structure, inclusion and agreement instead of accepting every response at face value.
- **Network attacker:** can alter proof files, payloads and RPC responses, delay or interrupt requests, and attempt to
  redirect verification to another chain.
- **Insider with database write access:** can attempt stale writes, conflicting branches, replay, rollback, or direct
  data manipulation. A database superuser who also replaces signing policy is outside the defended boundary.

## How to reproduce a defence

Project aliases used below:

| Alias | Test project |
|---|---|
| Acceptance | `tests/Vdo.Acceptance.Tests/Vdo.Acceptance.Tests.csproj` |
| CLI | `tests/Vdo.Cli.Tests/Vdo.Cli.Tests.csproj` |
| Core | `tests/Vdo.Core.Tests/Vdo.Core.Tests.csproj` |
| Crypto | `tests/Vdo.Crypto.Tests/Vdo.Crypto.Tests.csproj` |
| Memory | `tests/Vdo.Register.Memory.Tests/Vdo.Register.Memory.Tests.csproj` |
| Node | `tests/Vdo.Register.ScooterCoin.Node.Tests/Vdo.Register.ScooterCoin.Node.Tests.csproj` |
| Service | `tests/Vdo.Service.Tests/Vdo.Service.Tests.csproj` |

From the repository root, replace `<project>` with the row's project path and `<test>` with its exact test name:

```powershell
dotnet test <project> --configuration Release --filter "FullyQualifiedName~<test>"
```

For example, T04 is one focused test invocation:

```powershell
dotnet test tests/Vdo.Acceptance.Tests/Vdo.Acceptance.Tests.csproj --configuration Release --filter "FullyQualifiedName~ReorderedSignedHistoryIsInvalidEventWithoutPartialSuccess"
```

For a theory, this command runs that theory method, including the input named in the row. Offline `INVALID` rows also
assert all-or-nothing behaviour: no partially accepted head or success result. Register-write and RPC rows name their
online status or diagnostic instead of pretending that it is an offline verifier outcome. T20 is the only listed test
that needs local PostgreSQL utilities; it uses a temporary local cluster and is excluded from the quick gate.

## Threats and executable evidence

### Object, history, proof, and register writes

| ID | What the attacker does | What the platform does | Expected verdict | Exact executable evidence |
|---|---|---|---|---|
| T01 | Changes signed object claims after export. | Recomputes the object hash and checks the issue event's object binding before accepting any head. | `INVALID`, `invalid_event` (exit 11). | **Acceptance**, `tests/Vdo.Acceptance.Tests/TamperTests.cs`, `EveryFieldClassRejectsTheWholeExportedProof`, case `Claim`. |
| <a id="t02"></a>T02 | Replaces a transfer recipient. | Replays ownership and recomputes the event hash; the changed signed event invalidates the whole proof. | `INVALID`, `invalid_event` (exit 11). | **Acceptance**, `tests/Vdo.Acceptance.Tests/TamperTests.cs`, `EveryFieldClassRejectsTheWholeExportedProof`, case `Recipient`. |
| T03 | Replaces an event's predecessor hash to join a different branch. | Requires each event after issue to reference the immediately preceding event hash. | `INVALID`, `invalid_event` (exit 11). | **Acceptance**, `tests/Vdo.Acceptance.Tests/TamperTests.cs`, `EveryFieldClassRejectsTheWholeExportedProof`, case `PreviousHash`. |
| T04 | Reorders otherwise valid signed events. | Enforces contiguous sequence numbers and predecessor links in array order and returns no replayed head. | `INVALID`, `invalid_event`; no head. | **Acceptance**, `tests/Vdo.Acceptance.Tests/ThreatModelTests.cs`, `ReorderedSignedHistoryIsInvalidEventWithoutPartialSuccess`. |
| T05 | Reuses a proof for another object and correctly re-signs the outer proof with the trusted exporter key. | Checks the embedded object against every event's object ID and object hash before checking exporter trust. | `INVALID`, `invalid_event`; no head. | **Acceptance**, `tests/Vdo.Acceptance.Tests/ThreatModelTests.cs`, `CorrectlyResignedProofCannotBeReplayedForAnotherObject`. |
| T06 | Replaces the proof signature bytes. | Verifies the exporter signature over the domain-separated proof hash and fails closed. | `INVALID`, `invalid_signature` (exit 12). | **Acceptance**, `tests/Vdo.Acceptance.Tests/TamperTests.cs`, `EveryFieldClassRejectsTheWholeExportedProof`, case `ProofSignature`. |
| T07 | Supplies a mathematically valid object signature from a key absent from the explicit trust archive. | Requires exact archived key identity, role, network and policy; an embedded public key is not self-authorising. | `invalid_signature`; no head. | **Crypto**, `tests/Vdo.Crypto.Tests/TrustArchiveTests.cs`, `MathematicallyValidButUntrustedObjectKeyIsRejectedAsUntrusted`. |
| T08 | Attempts a transfer signed by someone other than the current owner. | The register checks the actor against the current owner and does not append the event. | `wrong_owner`; history unchanged. | **Memory**, definition in `tests/Vdo.Register.Conformance/RegisterConformanceTests.cs`, inherited by `MemoryConformanceTests`: `Transfer_by_wrong_owner_returns_wrong_owner`. |
| T09 | Races two transfers from the same head. | Allows exactly one head transition and returns the actual winning head to the loser. | One `final`; one `conflicting_transfer`; exactly two events. | **Acceptance**, `tests/Vdo.Acceptance.Tests/ConcurrencyAndRestoreTests.cs`, `ConcurrentConflictingTransfersHaveExactlyOneWinner`. |
| T10 | Reuses an idempotency key for a different transfer request. | Compares the stored request hash and refuses key reuse rather than appending or returning an unrelated result. | `idempotency_conflict`; history unchanged. | **Memory**, definition in `tests/Vdo.Register.Conformance/RegisterConformanceTests.cs`, inherited by `MemoryConformanceTests`: `Transfer_reused_key_with_other_request_returns_idempotency_conflict`. |
| T11 | Appends a transfer or another revoke after terminal revocation. | Enforces revocation as terminal and permits an exact retry to remain idempotent. | `revoked`; no additional event. | **Memory**, definition in `tests/Vdo.Register.Conformance/RegisterConformanceTests.cs`, inherited by `MemoryConformanceTests`: `Revoke_is_terminal_and_exact_retry_remains_idempotent`. |
| T12 | Removes final authoritative evidence or downgrades the head receipt to pending. | Requires at least one final authoritative receipt identifying the replayed head. | `not_final`. | **Core**, `tests/Vdo.Core.Tests/HistoryAndProofTests.cs`, `MissingFinalAuthoritativeHeadReceiptIsNotFinal`. |

### Keys, declared time, trust policy, and hostile input

| ID | What the attacker does | What the platform does | Expected verdict | Exact executable evidence |
|---|---|---|---|---|
| T13 | Moves and re-signs an object, event, receipt or proof to the old key's exclusive `valid_to` boundary (a declared-time/policy manipulation). | Applies `[valid_from, valid_to)` at the signed item's declared policy time; it does not use the verifier's wall clock. | `invalid_signature`. | **CLI**, `tests/Vdo.Cli.Tests/KeyRotationScenarioTests.cs`, `Every_rotated_role_is_rejected_outside_its_event_time_validity_window`. |
| T14 | Uses an issuer, owner, register or exporter key at or after its archived `compromised_from` time. | Trust archive v2 rejects that key at and after `T`, while retaining pre-`T` historical verification when ordinary validity also passes. | `invalid_signature` at/after `T`; the pre-`T` control remains valid. | **CLI**, `tests/Vdo.Cli.Tests/KeyRotationScenarioTests.cs`, `Compromised_from_rejects_at_and_after_T_but_not_before`. |
| T15 | Replaces an in-process trust archive with an older, replayed, or skipped revision. | Accepts only revision `current + 1`; rollback/replay and gaps are distinct failures. | `unsupported_version` for rollback/replay; `invalid_object` for a gap. | **Crypto**, `tests/Vdo.Crypto.Tests/TrustArchiveTests.cs`, `TrustArchiveRollbackAndReplayAreRefused`. |
| T16 | Truncates a proof file midway through its JSON bytes. | Strict JSON parsing fails before trust or metadata acceptance; the CLI emits no partial object ID or head. | `INVALID`, `invalid_object` (exit 10). | **Acceptance**, `tests/Vdo.Acceptance.Tests/ThreatModelTests.cs`, `TruncatedProofFileReturnsInvalidObjectWithoutPartialMetadata`. |
| T17 | Supplies different external payload bytes for an object with a signed payload binding. | Compares exact size and SHA-256 digest after the proof itself verifies. | `INVALID`, `payload_mismatch` (exit 20). | **CLI**, `tests/Vdo.Cli.Tests/OfflineAcceptanceTests.cs`, `Payload_match_and_mismatch_have_stable_outcomes`. |
| T18 | Supplies a proof larger than 16 MiB or a trust archive larger than 1 MiB. | Enforces the input byte limit before parsing and returns a stable safe error. | `INVALID`, `input_too_large` (exit 4). | **CLI**, `tests/Vdo.Cli.Tests/OfflineAcceptanceTests.cs`, `Missing_invalid_and_oversized_files_have_stable_safe_errors`. |

### PostgreSQL receipts and rollback

| ID | What the attacker does | What the platform does | Expected verdict | Exact executable evidence |
|---|---|---|---|---|
| T19 | Alters a PostgreSQL receipt's object ID, event hash, sequence, role, status, observation time, details, hash or signature. | Validates the closed receipt schema, hashes, event binding and authoritative register binding without partial success. | `INVALID`, `invalid_object` (or `unsupported_version` for a changed protocol). | **CLI**, `tests/Vdo.Cli.Tests/PostgreSqlOfflineAcceptanceTests.cs`, `Every_postgresql_receipt_field_class_fails_without_partial_success`. |
| T20 | Restores an older PostgreSQL backup, then creates a competing history and tries to reuse the old branch's receipt. | Keeps the two branches separate: the old winning receipt is absent in the restored database, a competitor can become current, and the restored current proof excludes the old branch's receipt. The previously exported proof remains a historical statement. | `not_found` for the unavailable old receipt; old proof remains `VALID_AS_EXPORTED`; no branch mixing. | **Acceptance**, `tests/Vdo.Acceptance.Tests/Samlad/ForkAndReorgTests.cs`, `P11ForkPostgreSqlBackupRollbackAndCompetingHistoryDoNotMixBranches`. Requires local PostgreSQL and backup utilities. |

### ScooterCoin commitments, inclusion, chain identity, and RPC observations

| ID | What the attacker does | What the platform does | Expected verdict | Exact executable evidence |
|---|---|---|---|---|
| T21 | Changes the event hash in a client-validated object-output transaction and correctly re-signs the outer receipt. | Recomputes txid and requires the exact canonical output script and event/recipient commitment. | `INVALID`, `invalid_anchor_commitment` (exit 21). | **CLI**, `tests/Vdo.Cli.Tests/ScooterCoinOfflineAcceptanceTests.cs`, `Every_scootercoin_failure_has_a_stable_code_and_no_partial_success`, case `invalid-commitment-resigned.vdo-proof.json`. |
| T22 | Changes the Merkle branch position/index and re-signs the receipt. | Recomputes the double-SHA-256 branch using the declared index and compares the result with the header Merkle root. | `INVALID`, `invalid_anchor_inclusion` (exit 23). | **CLI**, `tests/Vdo.Cli.Tests/ScooterCoinOfflineAcceptanceTests.cs`, `Every_scootercoin_failure_has_a_stable_code_and_no_partial_success`, case `broken-inclusion-resigned.vdo-proof.json`. |
| T23 | Supplies a block header whose hash or height does not match the declared block metadata. | Recomputes the canonical header hash and requires the declared height to equal the header height. | `INVALID`, `invalid_anchor_header` (exit 24). | **CLI**, `tests/Vdo.Cli.Tests/ScooterCoinOfflineAcceptanceTests.cs`, `Every_scootercoin_failure_has_a_stable_code_and_no_partial_success`, case `invalid-header-resigned.vdo-proof.json`. |
| T24 | Reorders receipts in a complete client-validated transfer history and re-signs them. | Requires complete export receipt order and coverage to be exactly sequences `0..head`. | `INVALID`, `receipt_event_mismatch` (exit 22). | **CLI**, `tests/Vdo.Cli.Tests/ScooterCoinOfflineAcceptanceTests.cs`, `Every_scootercoin_failure_has_a_stable_code_and_no_partial_success`, case `reordered-receipts-resigned.vdo-proof.json`. |
| T25 | Attaches a receipt belonging to another object and re-signs it. | Checks receipt object ID, sequence and event-hash linkage before profile acceptance. | `INVALID`, `receipt_event_mismatch` (exit 22). | **CLI**, `tests/Vdo.Cli.Tests/ScooterCoinOfflineAcceptanceTests.cs`, `Every_scootercoin_failure_has_a_stable_code_and_no_partial_success`, case `foreign-object-receipt-resigned.vdo-proof.json`. |
| T26 | Points the RPC client at a node reporting another chain name. | Checks the expected chain during startup and refuses to serve through that configuration. | Startup failure `VDO_SCOOTERCOIN_CHAIN_MISMATCH`. | **Node**, `tests/Vdo.Register.ScooterCoin.Node.Tests/ScooterCoinRpcChainTests.cs`, `Wrong_chain_is_refused`. |
| T27 | Points the RPC client at a node with the expected chain label but another genesis hash. | Checks both chain name and genesis hash, so a label alone is insufficient. | Startup failure `VDO_SCOOTERCOIN_GENESIS_MISMATCH`. | **Node**, `tests/Vdo.Register.ScooterCoin.Node.Tests/ScooterCoinRpcChainTests.cs`, `Wrong_genesis_is_refused`. |
| T28 | A lying node reports an inflated `confirmations` count for a shallow anchor. | Derives depth from observed active tip and block height rather than trusting that count. | Receipt remains `pending` with depth 1; it is not `final`. | **Node**, `tests/Vdo.Register.ScooterCoin.Node.Tests/ScooterCoinRpcChainTests.cs`, `Inflated_node_confirmations_cannot_make_a_shallow_anchor_final`. |
| T29 | Reachable nodes disagree about the block at the anchor height. | Keeps the observation pending, reports disagreement and denies a new proof export until nodes converge. | `pending`; `VDO_SCOOTERCOIN_NODE_DISAGREEMENT`; export HTTP 409. | **Service**, `tests/Vdo.Service.Tests/ServiceScooterCoinRpcTests.cs`, `Rpc_backend_keeps_disputed_anchor_pending_and_blocks_export`. |

## Defects found while writing this model

No production defect was found. Three evidence gaps were closed with tests in
`tests/Vdo.Acceptance.Tests/ThreatModelTests.cs`:

1. `ReorderedSignedHistoryIsInvalidEventWithoutPartialSuccess` pins the exact verdict for reordered signed history.
2. `CorrectlyResignedProofCannotBeReplayedForAnotherObject` proves that even a correctly re-signed outer proof cannot
   move a history to another object.
3. `TruncatedProofFileReturnsInvalidObjectWithoutPartialMetadata` exercises the real in-process CLI and pins the exact
   verdict and absence of partial metadata for a truncated file.

No serialised format or existing test vector changed.

## Not defended

- **Undetected key compromise before `compromised_from`.** A validly signed but malicious issuance or transfer before
  the declared compromise boundary can verify. The archive cannot discover compromise or establish an independent
  trusted time.
- **Malicious issuer or owner behaviour with an authorised key.** Cryptographic verification does not make a false
  business claim true and does not replace issuer governance or owner key custody.
- **A hostile database administrator who replaces both data and signing authority.** SQL constraints, hashes and
  anchors can provide detection references, but do not prevent a superuser from replacing the database, functions,
  receipt key and corresponding trust policy together.
- **Collusion of all relevant register or policy operators.** PostgreSQL is a trusted-operator model. ScooterCoin
  anchors do not make the SQL register decentralised, and a quorum of configured RPC nodes is not proof of independent
  organisations.
- **Current register state or permanent chain finality.** An old proof can remain `VALID_AS_EXPORTED` after revocation,
  rollback or reorganisation. Current state requires a fresh online observation. Simulator confirmation depth is not
  permanent finality.
- **Availability and unrestricted denial of service.** Byte, depth, array and timeout bounds reject the tested hostile
  inputs, but do not guarantee service capacity, database uptime, node reachability, or resistance to every resource
  exhaustion strategy.
- **Trust archive authenticity and persistent rollback across separate CLI invocations.** The archive is an explicit
  local policy input, not a signed root. The in-process revision store detects replacement rollback only while that
  store survives; filesystem permissions and distribution authenticity remain operational controls.
- **Production key custody and automatic rotation.** HSMs, secret stores, authenticated key distribution, online
  revocation checking, automatic determination of compromise time, and issuer rotation in register adapters' write
  path are not provided by these tests.
- **External document correctness without an explicit payload check.** A proof binds digest and size when present, but
  the CLI compares actual payload bytes only when `--payload` is supplied. Even a matching payload does not prove the
  truth of its contents.
- **Real-node behaviour inferred from simulators or fakes.** The RPC security rows above are in-process fake-node
  tests. They do not establish real-node consensus, multi-machine behaviour, proof-of-stake handling, or live service
  compatibility. Real-node client-validated object-output transfers are disabled.
- **Fabric organisational independence or live-network acceptance.** Fabric has separate offline profile tests, but
  they are not evidence of independent organisations or a running production Fabric network.

## Related specifications

- [Overview](overview.md)
- [Offline proof and verification specification](spec/vdo-proof-v1.md)
- [Key rotation and compromise](keys.md)
- [PostgreSQL measured guarantees](postgresql.md)
- [ScooterCoin anchoring and verification](scootercoin.md)
- [PostgreSQL event batches anchored in ScooterCoin](sql-anchoring.md)
