# `vdo-proof-v1`: offline proof and verification specification

Status: normative specification of the formats and offline behaviour implemented in this repository.

## 1. Scope and guarantee

This document specifies `vdo-object-v1`, history events with `event_version: 1`, `vdo-proof-v1`, their common
receipt envelope, trust archives `vdo-trust-archive-v1` and `vdo-trust-archive-v2`, and the six closed receipt
profiles accepted by offline verification. It also specifies the separate `vdo-fabric-msp-trust-v1` input.

The key words **MUST**, **MUST NOT**, **SHOULD**, **SHOULD NOT**, and **MAY** are to be interpreted as described in
RFC 2119 and RFC 8174. Field names, enumerated values, protocol identifiers, domains, and algorithm identifiers are
case-sensitive ASCII strings. `||` denotes byte concatenation. `ASCII(x)` denotes the ASCII bytes of `x`, including
an explicitly shown zero byte. `B64U(x)` denotes base64url without padding, with canonical zero trailing bits.

A verifier MUST NOT use a network, a register process, a wall-clock reading, or an implicit trust store. A successful
result means only that the exported object, history, signatures, trust policy, receipts, and requested payload checks
are valid as exported. It does **not** establish current register state, current best-chain membership, the truth of
business claims, the correctness of an external document, or independent real-world time. A revoked object can have a
valid exported proof; that is not approval for further use.

## 2. Inputs, JSON, and canonicalisation

### 2.1 Input files and strict JSON

The proof, trust archive, and optional Fabric MSP archive are separate local files. The following limits are
normative:

| Resource | Limit | Failure when exceeded |
|---|---:|---|
| Proof JSON bytes | 16 MiB (16,777,216) | `input_too_large` |
| Trust or MSP archive bytes | 1 MiB (1,048,576) | `input_too_large` |
| Proof JSON depth | 64 levels | `invalid_object` |
| Trust archive JSON depth | 32 levels | `invalid_object` |
| Proof JSON string or property name | 65,536 UTF-16 code units | `invalid_object` |
| Proof JSON array | 10,000 items | `invalid_object` |
| History | 1–10,000 events | `invalid_event` |
| Proof receipts | 1–256 receipts | `invalid_object` |
| Signatures in one event | 1–16 | `invalid_event` |
| `reason.text` | 1,024 UTF-16 code units | `invalid_event` |
| Trust keys | 1–4,096 entries | `invalid_object` |

A proof JSON file MUST contain exactly one JSON value encoded as strict UTF-8 without a byte-order mark. Empty input,
trailing data, comments, trailing commas, duplicate object names at any depth, unpaired surrogates, non-finite
numbers, and numbers outside the finite IEEE 754 binary64 range MUST be rejected. Ordinary JSON whitespace and object
member order are insignificant. JSON strings MUST NOT be Unicode-normalised. String and property-name limits count
UTF-16 code units, not Unicode scalar values or UTF-8 bytes. The root object is depth level one.

All fields listed for a versioned proof model are required, including nullable fields. Unknown fields in those model
records MUST be rejected. Only `claims` and the common receipt `details` value are open JSON objects; a closed receipt
profile subsequently closes its own `details` schema. Duplicate names are forbidden even in open objects.

A protocol integer (`event_version`, `sequence`, payload `size_bytes`, and head/receipt sequence) MUST use the JSON
token grammar `0|[1-9][0-9]*` and MUST be in `0..9007199254740991` (`2^53-1`). A fraction, exponent, plus sign,
leading zero, or negative sign is not canonical. Numbers inside open `claims` and `details` instead follow JCS
binary64 rules unless a closed profile imposes a stricter integer rule.

### 2.2 JCS (`jcs-rfc8785`)

Every JSON value used as hash input MUST be serialised with RFC 8785 JCS and encoded as UTF-8 without a BOM:

1. Object names are sorted lexicographically by their UTF-16 code units.
2. Strings retain their exact Unicode values. Only quotation mark, reverse solidus, the short control escapes, and
   lowercase `\\u00xx` escapes required by JCS are emitted; other characters are emitted directly.
3. Numbers are converted to finite binary64 values and formatted using ECMAScript number-to-string rules. Negative
   zero becomes `0`. Exponents use lowercase `e` and an explicit `+` for a non-negative exponent.
4. Arrays preserve order. No whitespace is emitted.

Changing only input whitespace or member order MUST NOT change a hash or an outcome. Changing a Unicode value, even to
another normalisation form, changes the signed value and MUST NOT be treated as canonical equivalence.

### 2.3 Primitive values

`object_id` and `proof_id` MUST be lowercase canonical 36-character UUIDs in D form and MUST NOT be the nil UUID. New
identifiers SHOULD be generated using cryptographically secure randomness. A PostgreSQL network identifier has the
same lowercase UUID requirement, but is not required to be non-nil by the common reader.

Every protocol timestamp MUST be exactly `yyyy-MM-ddTHH:mm:ss.fffZ`, 24 ASCII characters, representing a valid UTC
instant with exactly three fractional digits. Offsets, lowercase `z`, and other precision are invalid. Event
 timestamps need not be monotonic; sequence and hashes define history order.

Hashes, public keys, and signature values use non-empty canonical B64U. A `sha-256` hash decodes to exactly 32 bytes.
`key_id` MUST be `vdo-key:` followed by `B64U(SHA256(raw_public_key))`. This binding identifies a key but does not
make it trusted.

## 3. Common data model and hash domains

The following tables list exact field sets. A key reference is exactly `{key_id, suite, public_key}`. A signature is
exactly `{suite, key_id, value}`.

### 3.1 Object: `vdo-object-v1`

| Field | Rule |
|---|---|
| `format` | Exactly `vdo-object-v1`. |
| `object_id` | Canonical non-nil UUID. |
| `issuer`, `owner` | Valid key references. |
| `created_at` | Canonical timestamp. |
| `claims` | Any JSON object satisfying the common limits. |
| `payload` | `null`, or exactly `{media_type, digest, size_bytes}`. |
| `register` | Exactly `{track, network, protocol_version}`. |
| `hash_algorithm` | Exactly `sha-256`. |
| `issuer_signature` | Signature whose `key_id` and `suite` exactly match `issuer`. |

A non-null payload has a non-blank `media_type`, `digest` exactly `{algorithm, value}` with algorithm `sha-256` and a
32-byte hash, and a safe non-negative `size_bytes`. The payload bytes themselves are not embedded or normalised.

The register combinations are closed:

| `track` | `protocol_version` | `network` |
|---|---|---|
| `memory` | `vdo-memory-register-v1` | Non-blank synthetic test identifier |
| `postgresql` | `vdo-sql-register-v1` | Lowercase canonical installation UUID |
| `fabric` | `vdo-fabric-chaincode-v1` | Non-blank channel/genesis binding |
| `scootercoin` | `vdo-scootercoin-anchor-v1` or `vdo-scootercoin-transfer-v1` | Non-blank chain identifier |

For an object and its complete proof:

```text
object_unsigned = object with issuer_signature removed
object_hash = SHA256(ASCII("vdo-object-v1\0") || JCS(object_unsigned))
object_preimage = ASCII("vdo-object-signature-v1\0") || object_hash
```

### 3.2 History event: `event_version: 1`

| Field | Rule |
|---|---|
| `event_version` | Integer `1`. |
| `sequence` | Safe integer; zero for issue and then exactly one greater per event. |
| `operation` | `issue`, `transfer`, or `revoke`. |
| `object_id`, `object_hash` | Exactly match the embedded object and its computed hash. |
| `previous_hash` | `null` at sequence zero; otherwise the previous event's `event_hash`. |
| `actor` | Issuer at issue/revoke, current owner at transfer; see successor rule below. |
| `recipient` | First/new owner at issue/transfer; `null` at revoke. |
| `occurred_at` | Canonical declared event timestamp. |
| `reason` | `null`, or exactly `{code, text}`. |
| `event_hash` | B64U of the computed 32-byte event hash. |
| `signatures` | 1–16 signatures, including an actor-bound signature. |

`reason.code` MUST be non-blank. `reason.text` is required and is either `null` or a string within its limit. Revoke
MUST have a reason with a non-blank code. The complete offline verifier accepts exactly one unambiguous actor
signature; any additional non-actor signatures are not ignored and MUST also resolve and verify.

```text
event_unsigned = event with event_hash and signatures removed
event_hash = SHA256(ASCII("vdo-event-v1\0") || JCS(event_unsigned))
event_preimage = ASCII("vdo-event-signature-v1\0") || event_hash
```

Replay starts with `object.owner` and state `active`. Event zero MUST be `issue`, with null predecessor, actor equal to
`object.issuer`, and recipient equal to `object.owner`. Every later event MUST reference the immediately preceding
hash. Transfer requires the current owner as actor and a non-null recipient, which becomes the new owner. Revoke
requires a null recipient and the issuer as actor, changes state to `revoked`, retains the last owner, and is terminal.
An extra issue or any event after revoke is invalid.

A revoke MAY instead use an issuer successor only when the actor resolves as a trusted, valid, uncompromised `issuer`
for the object network at `occurred_at`, and the explicit `successor` chain beginning at the original issuer reaches
that actor. An arbitrary other issuer key is not sufficient.

### 3.3 Common receipt envelope

A receipt has exactly these fields:

```text
track, network, protocol_version, object_id, event_hash, sequence,
role, status, observed_at, details, receipt_hash, receipt_signature
```

`role` is `authoritative` or `anchor`; `status` is `pending`, `final`, or `reorged`; `observed_at` is canonical; and
`details` is an object. The receipt MUST identify the embedded object and the event at the same sequence and event
hash. Every authoritative receipt MUST exactly match the object's track, network, and protocol. An anchor MAY use a
different supported register, but never satisfies final authoritative head finality.

```text
receipt_unsigned = receipt with receipt_hash and receipt_signature removed
receipt_hash = SHA256(ASCII("vdo-receipt-v1\0") || JCS(receipt_unsigned))
receipt_preimage = ASCII("vdo-receipt-signature-v1\0") || receipt_hash
```

### 3.4 Proof: `vdo-proof-v1`

| Field | Rule |
|---|---|
| `format` | Exactly `vdo-proof-v1`. |
| `proof_id` | New canonical non-nil UUID. |
| `exported_at` | Canonical export timestamp. |
| `object` | Complete object. |
| `history` | Complete gap-free history from sequence zero. |
| `head` | Exactly `{sequence, event_hash, state, owner}`. |
| `receipts` | 1–256 receipts. |
| `exporter` | Exporter key reference. |
| `proof_hash` | B64U of the computed 32-byte proof hash. |
| `proof_signature` | Signature whose `key_id` and `suite` exactly match `exporter`. |

Head state is `active` or `revoked`. The entire declared head MUST equal replay output. At least one receipt MUST be
authoritative and final and MUST identify the replayed head.

```text
proof_unsigned = proof with proof_hash and proof_signature removed
proof_hash = SHA256(ASCII("vdo-proof-v1\0") || JCS(proof_unsigned))
proof_preimage = ASCII("vdo-proof-signature-v1\0") || proof_hash
```

## 4. Signature suites

Only `ed25519` and `ecdsa-secp256r1-sha256` are defined. A suite mismatch between a key reference and its signature is
`unsupported_algorithm`; a verifier MUST NOT try another suite or domain after failure.

| Suite | Public key | Signature | Operation |
|---|---|---|---|
| `ed25519` | Exactly 32 raw bytes | Exactly 64 raw bytes | Ed25519 over the complete domain preimage |
| `ecdsa-secp256r1-sha256` | Exactly 65-byte uncompressed X9.62 `04 || X || Y` | Exactly 64-byte IEEE P1363 `r || s` | ECDSA on NIST P-256 with SHA-256 over the complete preimage |

For Ed25519, public keys and the signature's `R` value MUST use canonical curve-point encodings: the encoded `y`
coordinate MUST be less than `2^255-19`, the point MUST be on the curve, and the sign bit MUST be canonical. Small-order
public keys and `R` values are invalid. The scalar `S` MUST satisfy `0 <= S < L`, where
`L = 2^252 + 27742317777372353535851937790883648493`.

For P-256, `r` and `s` are unsigned 32-byte big-endian integers. Both MUST be non-zero and less than the group order
`FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551`; `s` MUST also be at most half the group order
(low-S). DER, high-S, truncated, padded, and alternate encodings are invalid. Signers SHOULD normalise high-S to
low-S. Invalid key points, lengths, canonical B64U, and mathematical signatures produce `invalid_signature`.

The exact bytes signed are the object, event, receipt, and proof preimages above: an ASCII domain ending in one zero
byte followed by the corresponding raw 32-byte hash. The hash text or JSON text is not signed directly.

## 5. Trust archives and historical policy

### 5.1 Archive schema

A trust archive is strict UTF-8 JSON without duplicate names, with exact root fields `{format, version, keys}`. The
format is `vdo-trust-archive-v1` or `vdo-trust-archive-v2`. `version` is a positive 32-bit archive revision, separate
from the format suffix. Each key has these exact fields:

```text
key_id, suite, public_key, role, network, valid_from, valid_to, successor
```

V2 adds the required nullable field `compromised_from` to every key. V1 MUST NOT contain that field. `role` is
`issuer`, `owner`, `register`, or `exporter`. `network` is non-blank. `valid_from`, non-null `valid_to`, and non-null
`compromised_from` use the common timestamp format. Public key length, suite, bytes, and derived key ID MUST be valid.
Key IDs MUST be unique.

`valid_to`, when present, MUST be later than `valid_from`. A non-null `successor` MUST name a different key in the
same archive with the same role and network and with `valid_from` exactly equal to the predecessor's `valid_to`.
Successor chains MUST be acyclic. Overlapping validity periods and validity gaps are otherwise representable.

The literal network `*` is an explicit wildcard for issuer, owner, and exporter keys. It MUST NOT authorise a register
receipt: register keys always require an exact network match. The archive is a local policy input, not a signed root.
Persistent rollback detection across separate invocations is outside this format; an in-process replacement store
SHOULD accept only revision `current + 1`.

### 5.2 Authorisation

A key authorises a signature only when all of the following hold:

1. The exact key ID, suite, and (where a reference is embedded) public key match the archive entry.
2. Its role and network match the required policy, subject only to the non-register wildcard above.
3. The policy time is in the half-open interval `[valid_from, valid_to)`. An absent `valid_to` has no upper bound.
4. In V2, a non-null `compromised_from` time `T` rejects policy times at or after `T`; earlier times remain eligible.

Policy times are `created_at` for the object issuer, `occurred_at` for event signatures, receipt `observed_at` for
register signatures, and `exported_at` for the exporter. Issue/revoke actors require `issuer`; transfer actors require
`owner`; receipts require `register`; proof export requires `exporter`. Additional event signatures have no required
role, but their archived key MUST satisfy network, validity, and compromise policy at the event time. No embedded or
successor key is an implicit substitute for a missing historical archive entry.

## 6. Closed receipt profiles

Every receipt first satisfies the common envelope, hash, event binding, register signature, and trust rules. The
following additional rules apply to every receipt of the named track, not only to the head receipt.

### 6.1 Memory: `vdo-memory-register-v1`

Every memory receipt MUST be final and authoritative. `details` MUST be exactly:

```json
{"register_sequence": 1, "test_only": true}
```

`register_sequence` MUST be a canonical positive safe integer. After ordering memory receipts by event sequence, both
event sequence and register sequence MUST be strictly increasing; duplicates are invalid. This is a synthetic,
non-persistent test profile.

### 6.2 PostgreSQL: `vdo-sql-register-v1`

Every PostgreSQL receipt MUST be final and authoritative. The object MUST use the PostgreSQL track and protocol, and
receipt and object networks MUST match exactly. `details` MUST be exactly `{"isolation":"serializable"}`.

The result is a trusted operator attestation that the head was observed after a serializable committed write. Offline
verification cannot re-measure database isolation and does not protect against an administrator who replaces both the
database and its signing key.

### 6.3 ScooterCoin simulator profiles

The two profiles below use only the deterministic `scootercoin-simnet` binary format. They do not specify or accept a
real node wire format. Every ScooterCoin receipt MUST have network and `details.chain_id` equal to
`scootercoin-simnet`, and `details.genesis_hash` equal to the computed simulator genesis hash in section 6.3.4.

The exact permitted detail names are:

```text
chain_id, genesis_hash, raw_transaction, txid, output_index, block_header,
block_hash, block_height, merkle_branch, merkle_index, confirmation_depth,
required_confirmation_depth, observed_tip_hash
```

The first five names and the final three names are required. Block and Merkle material follows the nullability rules
below. Hashes in these details are exactly 64 lowercase hexadecimal characters. Integer detail fields MUST be JSON
integers in the signed 32-bit or 64-bit range identified below. `confirmation_depth` MUST be non-negative and
`required_confirmation_depth` at least one. Final status requires observed depth at least required depth; reorged
status requires observed depth zero. These depths and `observed_tip_hash` are signed export-time declarations, not a
current chain measurement.

#### 6.3.1 Canonical simulator transaction

`raw_transaction` is canonical B64U binary data. All integers are little-endian signed values. Its layout is:

```text
int32 version (= 1)
int32 input_count (0..1,000,000)
input_count times: 32-byte previous_txid || int32 previous_output_index
int32 output_count (1..1,000,000)
output_count times: int64 value || int32 script_length || script_utf8 ||
                    int32 data_length || data_bytes
```

Each previous output index MUST be non-negative and each `(previous_txid, index)` pair unique. Lengths MUST be in
`0..16 MiB` and exactly consume the declared bytes; script UTF-8 MUST be strict. Trailing bytes are invalid. An
`OP_RETURN` output MUST have value zero. Every other output MUST have a positive value, empty data, and a script of
the form `simkey:` followed by one or more ASCII letters, digits, `-`, or `_`.

`txid` MUST equal lowercase hex of `SHA256(SHA256(raw_transaction))`. Display and Merkle calculations do not reverse
hash byte order. `output_index` is signed 32-bit and MUST identify an existing output.

For `vdo-scootercoin-anchor-v1`, receipt role is `anchor`, output index is 1, and the transaction MUST contain exactly
one `OP_RETURN` output. That output's data MUST be exactly
`ASCII("vdo-scootercoin-anchor-v1\0") || raw_event_hash`. An anchor does not prove authoritative ownership or replace
the separately required authoritative head receipt.

For `vdo-scootercoin-transfer-v1`, role is `authoritative`, status is `final`, output index is zero, and output value
is exactly 1. The object register MUST itself use the transfer profile on `scootercoin-simnet`. The output script MUST
be exactly:

```text
simkey:vdo1_<object_id_32_lowercase_hex_without_hyphens>_<event_hash>_<recipient_key_id_after_vdo-key:>
```

The recipient is the event recipient, or the owner immediately before the event for revoke. Exactly one transaction
output may begin with `simkey:vdo1_<object_id_without_hyphens>_`. The value is a synthetic marker, not a monetary
claim.

Transfer receipts MUST have unique event sequences. One head-only transfer receipt is the legacy V1 form. Two or more
transfer receipts instead form a complete export: their count MUST equal history length and their receipt array order
MUST have sequences `0,1,...,head`. Sequence zero has a verified chain start. For every later event with the
immediately preceding transfer receipt present, the current transaction MUST have an input spending the preceding
receipt's txid at output zero. A missing link in a complete chain is `invalid_anchor_commitment`; gaps, duplicates,
and wrong order are `receipt_event_mismatch`. A legacy head-only transfer has no verified previous-output link.

#### 6.3.2 Block header

The three fields `block_header`, `block_hash`, and `block_height` MUST either all be absent/null or all be present and
non-null. A header is exactly `{version, previous_block_hash, merkle_root, time, height}`. Version is a positive signed
32-bit integer; time and height are non-negative signed 64-bit integers. Its canonical bytes are:

```text
int32_le(version) || previous_hash_bytes || merkle_root_bytes ||
int64_le(time) || int64_le(height)
```

`block_hash` MUST equal lowercase hex of double SHA-256 over those bytes, and `block_height` MUST equal the header
height. A mismatch is `invalid_anchor_header`. No previous-header chain or current best chain is checked.

#### 6.3.3 Merkle inclusion

Normally `merkle_branch` and `merkle_index` are both absent/null, or branch is an array of lowercase hashes and index
is a non-negative signed 32-bit integer. For compatibility, an empty branch with an absent/null index denotes absent
inclusion material. Any other partial form is malformed. Inclusion material requires a complete block header.

A branch has at most 20 levels. An empty branch requires index zero and txid equal to the header Merkle root. For each
sibling, combine raw 32-byte hashes as double SHA-256 of `current || sibling` when the current index is even, and
`sibling || current` when odd; then integer-divide the index by two. After the final level the index MUST be zero and
the computed value MUST equal the header Merkle root. A failed proof is `invalid_anchor_inclusion`.

#### 6.3.4 Simulator genesis binding

The genesis transaction is the canonical encoding of version 1, zero inputs, and one output with value 1,000,000,
script `simkey:genesis`, and empty data. Its txid is `g`. The genesis header is version 1, 32 zero previous-hash bytes,
Merkle root `g`, time zero, and height zero. The expected `genesis_hash` is the double SHA-256 of that header,
expressed as lowercase hex. For the committed deterministic profile this value is
`56dbac6b36828d44a4bf636b6dba70f87dec69b140f768a6152bb64b5ee3c1e5`.

#### 6.3.5 PostgreSQL batch anchor: `vdo-postgresql-scootercoin-anchor-v1`

This complementary receipt profile uses the simulator transaction and block rules above, but the on-chain commitment is
a batch root rather than the event hash. It is valid only as an `anchor` receipt with status `final` when the embedded
object itself uses `postgresql` / `vdo-sql-register-v1`. The protocol MUST NOT be used as an object's register
protocol. At most one receipt of this profile is permitted for an event sequence.

In addition to the common ScooterCoin detail names, this profile permits exactly and requires:

```text
batch_id, batch_root, first_register_sequence, last_register_sequence,
batch_event_count, batch_merkle_index, batch_merkle_branch
```

`batch_id` is a canonical non-nil UUID. `batch_root` is a 32-byte B64U hash. The register positions are positive signed
64-bit integers with first not greater than last. `batch_event_count` is in `1..10,000`; `batch_merkle_index` is a
non-negative signed 32-bit integer below that count. `batch_merkle_branch` contains at most 14 B64U 32-byte hashes.

Starting with the raw event hash, each branch level combines `current || sibling` for an even current index and
`sibling || current` for an odd index using double SHA-256, then integer-divides the index by two. The final index MUST
be zero and the computed value MUST equal `batch_root`. A failure is `invalid_anchor_inclusion`. The transaction output
MUST contain exactly `ASCII("vdo-scootercoin-anchor-v1\0") || raw_batch_root`, so a commitment mismatch is
`invalid_anchor_commitment`.

The block header and transaction Merkle branch are mandatory, not optional, for this final profile. Together the two
levels prove that the event was included in the committed batch root and that its transaction occurred in the declared
block header at export time. They do not prove current best-chain membership, current ownership, or claim truth.

### 6.4 Fabric: `vdo-fabric-chaincode-v1`

Fabric verification requires an explicit `vdo-fabric-msp-trust-v1` archive whenever the object or any receipt uses the
Fabric track, and forbids that argument otherwise. The archive root requires:

```text
format, channel_id, genesis_hash, chaincode_name, chaincode_version, package_id,
required_endorsing_organizations, required_committing_organizations, anchors
```

Required policy arrays and anchors MUST be non-empty arrays. Each anchor requires `{msp_id, certificate_pem, not_before, not_after}`;
its times use the common timestamp format. The MSP network is `channel_id + ":" + genesis_hash` and MUST equal both
the object register network and receipt network. A mismatch is `invalid_signature`.

Every Fabric receipt MUST be final, authoritative, and on the MSP network. `details` permits exactly and requires:

```text
channel_id, genesis_hash, chaincode_name, chaincode_version, package_id,
txid, block_number, block_hash, validation_code, endorsing_organizations,
committing_organizations, prepared_transaction, block
```

The first five values MUST exactly match the MSP archive, and `validation_code` MUST be `VALID`. `block_number` is an
unsigned 64-bit JSON integer. The two organisation fields are string arrays. `prepared_transaction` and `block` are
B64U protobuf payloads using the wire-compatible fields below.

| Message | Fields used by this profile |
|---|---|
| `Envelope` | `payload=1`, `signature=2` |
| `Payload` | `header=1`, `data=2` |
| `Header` | `channel_header=1`, `signature_header=2` |
| `ChannelHeader` | `type=1`, `channel_id=4`, `tx_id=5`, `extension=7` |
| `ChaincodeHeaderExtension` | `chaincode_id=2` |
| `ChaincodeID` | `name=1` |
| `Block` | `header=1`, `data=2`, `metadata=3` |
| `BlockHeader` | `number=1`, `previous_hash=2`, `data_hash=3` |
| `BlockData` | repeated `data=1` |
| `BlockMetadata` | repeated `metadata=1` |
| `Metadata` | `value=1`, repeated `signatures=2` |
| `MetadataSignature` | `signature_header=1`, `signature=2` |
| `SignatureHeader` | `creator=1`, `nonce=2` |
| `Transaction` | repeated `actions=2` |
| `TransactionAction` | `payload=2` |
| `ChaincodeActionPayload` | `action=2` |
| `ChaincodeEndorsedAction` | `proposal_response_payload=2`, repeated `endorsements=3` |
| `Endorsement` | `endorser=1`, `signature=2` |
| `SerializedIdentity` | `mspid=1`, `id_bytes=2` |

The verifier MUST perform all of these checks:

1. Parse the prepared envelope and block. The block header number MUST equal `block_number`.
2. Compute the block hash as lowercase SHA-256 hex over the DER encoding of
   `SEQUENCE { INTEGER block_number, OCTET STRING previous_hash, OCTET STRING data_hash }`. It MUST equal
   `block_hash`.
3. Require exactly one block data item equal to the prepared envelope's protobuf serialisation. Block metadata index
   2 MUST exist and contain a validation filter whose byte at that transaction index is zero (`VALID`).
4. In the envelope payload, require the channel header's channel ID and transaction ID to match the MSP archive and
   receipt `txid`, and its extension's chaincode name to match the archive.
5. For every endorsement in every transaction action, parse the exact endorser identity, require its MSP ID and PEM
   certificate to equal one archive anchor, and require receipt observation time in the inclusive anchor interval
   `[not_before, not_after]`. Verify the certificate's ECDSA public key with SHA-256 and a DER signature over
   `proposal_response_payload || serialised_identity_bytes`. The actual endorser set is the distinct MSP IDs.
6. Parse block metadata index zero. For every commit signature, resolve the creator from its signature header under
   the same exact-anchor and time rules. Verify ECDSA/SHA-256 with a DER signature over
   `metadata.value || signature_header_bytes || block_header_bytes`. The actual committer set is the distinct MSP IDs.
7. Require the actual endorser and committer sets to equal the respective declared arrays as sets, with no declared
   duplicates, and to contain every organisation required by the corresponding MSP policy.

If well-formed declared organisation arrays omit a required organisation, the outcome is `policy_denied`. Other
Fabric payload, block, certificate, or attestation failures are `invalid_object`. The envelope's outer signature,
block data hash, header previous hash, certificate chain, current ledger state, and organisational independence are
not independently established by this profile.

## 7. Verification procedure and outcomes

A conforming offline verifier MUST fail closed and return no partially accepted proof metadata. To keep stable error
selection, it applies the following procedure in order:

1. Validate command arguments and read the proof, enforcing its byte limit.
2. Parse strict proof JSON and the exact proof/object/event/receipt schemas.
3. Read and validate the explicitly selected trust archive.
4. Determine whether Fabric MSP input is required; reject a missing or forbidden MSP argument with
   `invalid_arguments`. Read and validate a supplied MSP archive.
5. For every ScooterCoin receipt, check object ID, sequence range, and exact event-hash linkage. A failure here is
   `receipt_event_mismatch`.
6. Validate common model shape, key IDs, canonical primitive encodings, supported algorithms and versions, collection
   limits, and signature-to-reference bindings.
7. Recompute the object hash; replay the complete event chain, including successor policy; validate every event hash;
   and require exact equality with the declared head.
8. Recompute every receipt hash and validate common event and authoritative-register binding. Require a final
   authoritative head receipt. Recompute the proof hash.
9. Verify the object signature mathematically, then issuer trust at `created_at`.
10. For every event in order, verify every signature. Resolve additional keys through the archive and enforce their
    event-time policy. Require exactly one actor signature and enforce the actor's role/network/time trust.
11. For every receipt, resolve exact register trust at `observed_at` and verify the receipt signature over its domain
    preimage.
12. Verify the proof signature mathematically and exporter trust at `exported_at`.
13. Verify every Fabric receipt against the explicitly supplied MSP archive and policies.
14. Verify all memory, PostgreSQL, and ScooterCoin consistency profiles, including transactions, commitments, block
    headers, Merkle branches, and transfer lineage.
15. If a payload path was supplied, require a non-null object payload, compare exact file size before hashing, and
    compare SHA-256 of the exact bytes using a constant-time comparison. A mismatch is `payload_mismatch`.
16. Only after every requested check succeeds, emit `VALID_AS_EXPORTED`, exit zero, and report the replayed metadata.
    Otherwise emit `INVALID` with exactly one stable error code and a non-zero exit code.

The two outcome codes are therefore `VALID_AS_EXPORTED` and `INVALID`. CLI exit mappings are:

| Exit | Error code | Meaning |
|---:|---|---|
| 0 | none | `VALID_AS_EXPORTED`; every requested check passed. |
| 2 | `invalid_arguments` | Invalid command, missing required argument, or forbidden/missing MSP selection. |
| 3 | `input_unavailable` | A selected proof, archive, or payload file cannot be read. |
| 4 | `input_too_large` | A proof exceeds 16 MiB or an archive exceeds 1 MiB. |
| 10 | `invalid_object` | Object, proof, receipt, archive, MSP, primitive, or non-event hash/schema failure. |
| 11 | `invalid_event` | Event schema/hash, history, ownership replay, or declared head failure. |
| 12 | `invalid_signature` | Signature, key binding, role, network, time, compromise, or trust anchor failure. |
| 13 | `not_final` | No final authoritative receipt for the exported head. |
| 14 | `unsupported_version` | Unknown proof/object/event/archive/receipt protocol version. |
| 15 | `unsupported_algorithm` | Unknown or inconsistent hash/signature algorithm. |
| 16 | `wrong_owner` | Stable register code for a transfer by a non-owner; offline replay normally uses `invalid_event`. |
| 17 | `revoked` | Stable register-write rejection; a valid exported revoked history still exits zero. |
| 18 | `stale_head` | Stable register-write code for a stale head. |
| 19 | `conflicting_transfer` | Stable register-write code for a losing competing transfer. |
| 20 | `payload_mismatch` | Payload size/hash mismatch, or payload supplied for an object without one. |
| 21 | `invalid_anchor_commitment` | ScooterCoin event/object/recipient commitment or spend-link failure. |
| 22 | `receipt_event_mismatch` | ScooterCoin receipt linkage, coverage, order, or duplicate failure. |
| 23 | `invalid_anchor_inclusion` | ScooterCoin Merkle inclusion failure. |
| 24 | `invalid_anchor_header` | ScooterCoin block hash or height mismatch. |
| 25 | `malformed_anchor_receipt` | ScooterCoin detail, integer, transaction, or finality encoding failure. |
| 27 | `policy_denied` | Declared Fabric organisations do not satisfy explicit MSP policy. |
| 70 | `internal` | Unexpected internal failure; no stack trace or sensitive detail is exposed. |

`wrong_owner`, `revoked`, `stale_head`, and `conflicting_transfer` are listed because they are stable protocol codes,
not because ordinary offline history replay remaps its structural failures to them. Other service/register codes such
as `not_found`, `already_exists`, `idempotency_conflict`, and `register_unavailable` are not offline proof outcomes.

## 8. Versioning and compatibility

Format identifiers are opaque version boundaries, not numeric ranges. A verifier that encounters an unknown format,
event version, mandatory receipt protocol, or algorithm MUST reject it with `unsupported_version` or
`unsupported_algorithm`. It MUST NOT ignore unknown proof fields, guess semantics, downgrade a version, or return full
success from partial verification.

Any change to a serialised object, event, receipt, or proof format requires a new format version and new golden and
negative vectors. Existing V1 bytes and signatures MUST NOT be rewritten. New verifiers MAY support several explicit
versions side by side. Historical algorithms MAY be retired for new objects while remaining available under explicit
policy for old proofs. Trust archive V2 changes only the archive schema; it does not alter object or proof bytes.

## 9. Discrepancies found

The following discrepancies were found while reconciling the Swedish documents, implementation, and golden vectors:

1. **Simulator Merkle limits versus the offline CLI.** `docs/drift/scootercoin-simulering.md` and the simulator's
   Merkle primitive require at most 20 branch levels and complete consumption of the transaction index. The CLI's
   independent receipt-profile implementation initially omitted both checks. The golden vectors all use short,
   fully consumed branches, so they do not resolve this disagreement. The specification follows the documented
   simulator rule; the CLI verifier is corrected and negative tests cover both omissions. No golden vector changes.
2. **Real-node and simulator Merkle descriptions have different scope.** `docs/en/scootercoin.md` describes the real
   local-node verifier, including its raw-header and transaction-layout rules, while the offline CLI profile in this
   specification is explicitly simulator-only. Those statements are not applied to simulator receipts. No document
   or code correction is needed for this distinction.

No golden vector was changed. No disagreement was resolved by guessing a new serialised representation.
