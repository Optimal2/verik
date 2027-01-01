# Verik local HTTP API v1 reference

This is the implemented local development API, not a production authentication or tenant model. The executable
[CLI and HTTP tutorial](tutorial.md) creates real signed examples against memory and the ScooterCoin simulator.
Objects, events, receipts and proofs retain the versioned formats in the [architecture specification](../arkitektur.md).

## Transport, authentication and shared rules

The default base URL is `http://127.0.0.1:5080`; this tutorial's second service uses port 5081. All response bodies
are UTF-8 JSON. Every `/v1` route requires:

```text
X-Vdo-Development-Key: synthetic-local-development
```

`GET /health` is anonymous. The `VdoDevelopment` scheme is synthetic and startup is refused in Production. An explicitly
configured `Development:Key` must be non-empty; a blank value fails startup with `VDO_CONFIG_DEV_AUTH_KEY_INVALID` rather
than becoming a blank credential. All POST routes require exactly one `Idempotency-Key` header of 1–256 characters without
leading/trailing whitespace, plus `Content-Type: application/json` with no charset or `charset=utf-8`.

- Repeating the same key and exact logical command returns the original result without another event.
- Reusing a key for another command returns 409 `idempotency_conflict`.
- Use a new key for a new intentional operation. After an uncertain transport result, retry the identical command
  with the original key a bounded number of times.
- Transfer/revoke bodies bind `expected_previous_hash` to the signed head. A competing transfer returns 409
  `conflicting_transfer`; other stale writes use `stale_head`; every later write after revocation uses `revoked`.

Default input limits are 16 MiB per body, 64 JSON levels, 65,536 UTF-16 code units per string/property name and 1,024
items per object/array. Exceeding the body limit gives 413 with the operation's validation code; other JSON-limit
failures give 400. The default request timeout is 30 seconds and gives 408 `internal`. These are hard safety bounds,
not values a client may silently increase. Adapter write-attempt, retry-delay, command-timeout, confirmation-depth and
anchoring-batch settings are likewise validated before HTTP starts; invalid values produce their stable `VDO_CONFIG_*`
startup error instead of a first-request failure.

## Shared JSON schemas

Field names are `snake_case`. Timestamps are UTC with exactly millisecond `Z` form. Hashes and key/signature bytes are
base64url without padding. UUIDs are lowercase canonical `D` form. Unknown envelope/query fields, duplicate JSON
fields and non-canonical protocol integers are rejected.

### Key, signature, object and event

| Schema | Required fields and rules |
|---|---|
| `KeyReference` | `{key_id,suite,public_key}`. This tutorial uses `ecdsa-secp256r1-sha256`; the key ID derives from the raw public key. |
| `Signature` | `{suite,key_id,value}`. The suite/key ID identify the signer; `value` signs the canonical preimage. |
| `RegisterReference` | `{track,network,protocol_version}`. It must exactly match the active adapter returned by `GET /v1/register`. |
| `PayloadReference` | Nullable. When present, it binds the external payload's digest and exact byte size; payload bytes are never sent in the object envelope. |
| `EventReason` | Nullable on issue/transfer, required on revoke: `{code,text}` with a machine-readable reason code and text. |
| `VdoObject` | `{format:"vdo-object-v1",object_id,issuer:KeyReference,owner:KeyReference,created_at,claims:object,payload:PayloadReference|null,register:RegisterReference,hash_algorithm:"sha-256",issuer_signature:Signature}`. The issuer signature covers the canonical unsigned object. |
| `VdoHistoryEvent` | `{event_version:1,sequence,operation,object_id,object_hash,previous_hash,actor:KeyReference,recipient:KeyReference|null,occurred_at,reason:EventReason|null,event_hash,signatures:[Signature,...]}`. Issue is sequence 0 with null previous hash; transfer has a recipient; revoke has null recipient and a reason. Every additional signature must also resolve to an exact trusted key whose network, validity interval and `compromised_from` policy permit the event time. |

### CommitResult and receipt

Every successful POST returns:

```json
{
  "status": "final",
  "event_hash": "BASE64URL_EVENT_HASH",
  "sequence": 0,
  "receipt": {
    "track": "memory",
    "network": "synthetic-tutorial-memory",
    "protocol_version": "vdo-memory-register-v1",
    "object_id": "11111111-1111-4111-8111-111111111111",
    "event_hash": "BASE64URL_EVENT_HASH",
    "sequence": 0,
    "role": "authoritative",
    "status": "final",
    "observed_at": "2026-03-04T10:15:32.123Z",
    "details": {"register_sequence": 1, "test_only": true},
    "receipt_hash": "BASE64URL_RECEIPT_HASH",
    "receipt_signature": {"suite": "ecdsa-secp256r1-sha256", "key_id": "vdo-key:SYNTHETIC", "value": "BASE64URL_SIGNATURE"}
  }
}
```

The UUID and base64url strings above are schematic placeholders, not valid signed input. `status` is `final` or an
adapter-specific non-final status such as `pending`/`reorged`. Final writes return 201; non-final writes return 202.
`details` is an adapter-specific JSON object. ScooterCoin includes transaction, block/inclusion, confirmation-depth
and object-output linkage material; the [ScooterCoin guide](scootercoin.md) defines those guarantees.

### Exported proof

`GET .../proof` returns a complete signed object:

```json
{
  "format": "vdo-proof-v1",
  "proof_id": "22222222-2222-4222-8222-222222222222",
  "exported_at": "2026-03-04T10:20:30.123Z",
  "object": {"format": "vdo-object-v1"},
  "history": [{"event_version": 1, "sequence": 0, "operation": "issue"}],
  "head": {"sequence": 0, "event_hash": "BASE64URL_EVENT_HASH", "state": "active", "owner": {"key_id": "vdo-key:SYNTHETIC"}},
  "receipts": [{"role": "authoritative", "status": "final", "event_hash": "BASE64URL_EVENT_HASH"}],
  "exporter": {"key_id": "vdo-key:SYNTHETIC-EXPORTER", "suite": "ecdsa-secp256r1-sha256", "public_key": "BASE64URL_PUBLIC_KEY"},
  "proof_hash": "BASE64URL_PROOF_HASH",
  "proof_signature": {"suite": "ecdsa-secp256r1-sha256", "key_id": "vdo-key:SYNTHETIC-EXPORTER", "value": "BASE64URL_SIGNATURE"}
}
```

For readability only, the nested `object`, `history`, `head`, `receipts` and signature entries are abbreviated here;
actual responses contain every required field from the shared schemas. `head` is
`{sequence,event_hash,state,owner,receipt_status}` from the register, replayed and checked by the service. `state` is
`active` or `revoked`. Memory/PostgreSQL export the final head receipt; ScooterCoin exports an authoritative receipt
for every event in history order. No incomplete proof is returned for a non-final head.

### Problem Details

Errors use `application/problem+json` (RFC 9457):

```json
{
  "type": "about:blank",
  "title": "Another transfer won from the expected head.",
  "status": 409,
  "code": "conflicting_transfer",
  "details": {"sequence": 1, "event_hash": "BASE64URL_WINNER_HASH"}
}
```

`code` is the stable machine-readable contract. `title` is generic safe text. Optional `details` contains only safe
register observations such as current head or receipt status. Stack traces, request bodies, SQL, connection strings,
private keys and signature bytes are never included.

## Routes

<!-- vdo-api-route: GET /health -->
### GET /health

Anonymous liveness and, when the separately configured ScooterCoin RPC backend exists, safe node-health summaries.
The tutorial simulator and memory profiles return only `{"status":"ok"}`. This route does not call the selected
ordinary register and does not prove persistence or business-operation availability.

**Request schema:** No body, authentication header or query fields.

**Response schema:** `{status:"ok"}`. The RPC-only profile can return `status:"degraded"` and
`scootercoin_rpc:{diagnostic_code,nodes:[{alias,reachable,height,lag,agreement_state,status,diagnostic_code},...]}`;
it never returns node URLs or credentials.

**Status codes:** `200` for a completed health observation, including a completed `degraded` RPC observation; `400` for
unexpected query fields; `408` if the health request itself exceeds its time limit.

**Error codes:** `invalid_object` on 400 and `internal` on 408/500. No `/v1` development credential is required.

<!-- vdo-api-route: GET /v1/register -->
### GET /v1/register

Returns the one explicitly selected adapter. There is no fallback to memory or between simulator/RPC modes.

**Request schema:** Development header; no body and no query fields.

**Response schema:** `{adapter,track,network,protocol_version,finality_rule,persistent}`. For memory, adapter/track
are `memory`, protocol is `vdo-memory-register-v1`, and `persistent:false`. For the tutorial ScooterCoin simulator,
adapter/track are `scootercoin`, network is `scootercoin-simnet`, protocol is `vdo-scootercoin-transfer-v1`, and
`persistent:false`.

**Status codes:** `200` on success; `400` for unexpected query fields; `401` for missing/wrong development
authentication; `408`/`500` for safe timeout/internal failures.

**Error codes:** `invalid_object` (400), `policy_denied` (401), `internal` (408/500). Unknown adapter configuration
is a startup `VDO_CONFIG_*` error, not an HTTP fallback response.

<!-- vdo-api-route: POST /v1/objects -->
### POST /v1/objects

Issues a new object and its signed issue event. Client software, not the service, holds issuer/owner private keys.

**Request schema:** Headers `Idempotency-Key` and `Content-Type: application/json`. Body exactly
`{object:VdoObject,event:VdoHistoryEvent}`. `event.operation` is `issue`, sequence 0, previous hash null, and its
object ID/hash, issuer and recipient match the object. The `Location` response header is `/v1/objects/{object_id}`.

**Response schema:** `CommitResult` as defined above, with sequence 0 and the issue receipt. 201 means final; 202 is
a non-final register result.

**Status codes:** `201`, `202`; `400` malformed/duplicate/over-depth/unknown-envelope JSON or invalid idempotency;
`401`; `403` register policy refusal; `409` duplicate object or idempotency conflict; `413` body too large; `415`
wrong media type/charset; `422` semantic, hash, history, signature, trust or register-binding rejection; `408`,
`500`, `503` safe timeout/internal/register failures.

**Error codes:** `invalid_object` (400/413/422), `invalid_event` (422), `invalid_signature` (422),
`unsupported_version` (422), `unsupported_algorithm` (422), `policy_denied` (401/403), `already_exists` (409),
`idempotency_conflict` (409), `unsupported_media_type` (415), `internal` (408/500), `register_unavailable` (503).

<!-- vdo-api-route: GET /v1/objects/{id} -->
### GET /v1/objects/{id}

Reads the exact stored object and its canonical object hash.

**Request schema:** Development header; lowercase canonical non-empty UUID path parameter `id`; no body/query fields.

**Response schema:** `{object:VdoObject,object_hash:string}`.

**Status codes:** `200`; `400` non-canonical ID or unexpected query; `401`; `404` unknown object; `408`, `500`, `503`
safe timeout/internal/register failures.

**Error codes:** `invalid_object` (400), `policy_denied` (401), `not_found` (404), `internal` (408/500),
`register_unavailable` (503).

<!-- vdo-api-route: GET /v1/objects/{id}/head -->
### GET /v1/objects/{id}/head

Reads the register's one authoritative head, not a client-selected history suffix.

**Request schema:** Development header; canonical UUID `id`; no body/query fields.

**Response schema:** `{sequence,event_hash,state,owner:KeyReference,receipt_status}`. `state` is `active` or
`revoked`; owner is the current historical holder; `receipt_status` can be `final`, `pending` or `reorged` depending
on the adapter observation.

**Status codes:** `200`; `400` invalid ID/query; `401`; `404` unknown object; `408`, `500`, `503`.

**Error codes:** `invalid_object` (400), `policy_denied` (401), `not_found` (404), `internal` (408/500),
`register_unavailable` (503).

<!-- vdo-api-route: GET /v1/objects/{id}/history -->
### GET /v1/objects/{id}/history

Returns ascending, gap-free signed events. Pagination does not create another history or register.

**Request schema:** Development header; canonical UUID `id`; no body. Optional query fields `after_sequence`
(exclusive, default `-1`) and `limit` (1–1000, default 100). Each may appear at most once and must be a canonical
decimal integer without plus, whitespace or leading zeroes. No other query fields are accepted.

**Response schema:** `{events:[VdoHistoryEvent,...],next_after_sequence:integer|null,has_more:boolean}`. When more
events exist, `next_after_sequence` is the last returned sequence and `has_more:true`; at the end it is null and
`has_more:false`.

**Status codes:** `200`; `400` invalid ID, query field or page bound; `401`; `404` unknown object; `408`, `500`, `503`.

**Error codes:** `invalid_object` (400 invalid ID), `invalid_event` (400 invalid query/pagination),
`policy_denied` (401), `not_found` (404), `internal` (408/500), `register_unavailable` (503).

<!-- vdo-api-route: POST /v1/objects/{id}/transfers -->
### POST /v1/objects/{id}/transfers

Appends a signed transfer from the current owner to a recipient. Exactly one competing transfer can win from a head.

**Request schema:** Canonical UUID `id`; development, idempotency and JSON content headers. Body exactly
`{event:VdoHistoryEvent,expected_previous_hash:string}`. `event.operation:"transfer"`; event object ID, object hash,
sequence and previous hash match the stored object and expected head; actor is current owner and recipient is non-null.

**Response schema:** `CommitResult` with the accepted event's new sequence/hash and receipt. 201 final, 202 non-final.
A refused response is Problem Details and appends no event.

**Status codes:** `201`, `202`; `400` malformed envelope/idempotency; `401`; `403`; `404` unknown object; `409`
`conflicting_transfer`, `revoked`, or `idempotency_conflict`; `413`; `415`; `422` event/signature/trust/owner/version
rejection; `408`, `500`, `503`.

**Error codes:** `invalid_event` (400/413/422), `invalid_signature` (422), `wrong_owner` (422),
`unsupported_version` (422), `unsupported_algorithm` (422), `policy_denied` (401/403), `not_found` (404),
`conflicting_transfer` (409), `revoked` (409), `idempotency_conflict` (409), `unsupported_media_type` (415),
`internal` (408/500), `register_unavailable` (503).

<!-- vdo-api-route: POST /v1/objects/{id}/revocations -->
### POST /v1/objects/{id}/revocations

Appends the issuer's terminal signed revocation. Object/history remain readable and exportable.

**Request schema:** Canonical UUID `id`; development, idempotency and JSON content headers. Body exactly
`{event:VdoHistoryEvent,expected_previous_hash:string}`. `event.operation:"revoke"`, actor is the object issuer,
recipient null, reason non-null, and object ID/hash, sequence and previous hash match the current head.

**Response schema:** `CommitResult` with the revocation event and receipt. 201 final, 202 non-final. Subsequent head
reads show `state:"revoked"` once final.

**Status codes:** `201`, `202`; `400`; `401`; `403`; `404`; `409` `stale_head`, `revoked`, or
`idempotency_conflict`; `413`; `415`; `422`; `408`, `500`, `503`.

**Error codes:** `invalid_event` (400/413/422), `invalid_signature` (422), `unsupported_version` (422),
`unsupported_algorithm` (422), `policy_denied` (401/403), `not_found` (404), `stale_head` (409), `revoked` (409),
`idempotency_conflict` (409), `unsupported_media_type` (415), `internal` (408/500), `register_unavailable` (503).

<!-- vdo-api-route: GET /v1/objects/{id}/proof -->
### GET /v1/objects/{id}/proof

Builds and self-verifies a signed export of the complete current history. It creates no new register receipt and does
not turn historical export state into an online current-state guarantee.

**Request schema:** Development header; canonical UUID `id`; no body/query fields.

**Response schema:** Complete `vdo-proof-v1` as defined above, media type `application/json`, with
`Content-Disposition: attachment; filename="<id>.vdo-proof.json"`. `proof_id` and `exported_at` are fresh;
`proof_hash` and `proof_signature` bind the complete export. 200 requires a final authoritative head receipt.

**Status codes:** `200`; `400` invalid ID/query; `401`; `404`; `409` `not_final` with safe `details.status`; `408`,
`422`, `500`, `503` for safe validation, timeout, internal or register failures. No partial/unsigned proof is returned.

**Error codes:** `invalid_object` (400/422), `invalid_event` (422), `invalid_signature` (422),
`policy_denied` (401), `not_found` (404), `not_final` (409), `internal` (408/500), `register_unavailable` (503).

## Offline verification relationship

Use `vdo verify <proof> --trust <archive> --json`. `VALID_AS_EXPORTED` covers the exported structure, hashes, history,
signatures, trust intervals/roles and receipts. Optional `--payload` checks an external file's exact bytes/size;
Fabric additionally requires its explicit `--msp` archive. `current_register_state_checked` is always false, and
ScooterCoin `current_best_chain_checked` is false when anchor checks are present. See the [tutorial](tutorial.md) for
receipt fields, tamper results and every stable CLI error code.
