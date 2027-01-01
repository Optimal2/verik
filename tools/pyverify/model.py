# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Closed VDO model schemas, hashes, and event-chain replay."""

from __future__ import annotations

from datetime import datetime, timezone
import hashlib
import hmac
import re
import uuid
from typing import Any, Callable

from .errors import VerificationFailure
from .jsoncodec import (
    JsonNumber,
    b64u_decode,
    canonical_json,
    hash_bytes,
    key_id,
    safe_integer,
    without,
)


PROOF_FIELDS = (
    "format", "proof_id", "exported_at", "object", "history", "head", "receipts",
    "exporter", "proof_hash", "proof_signature",
)
OBJECT_FIELDS = (
    "format", "object_id", "issuer", "owner", "created_at", "claims", "payload",
    "register", "hash_algorithm", "issuer_signature",
)
EVENT_FIELDS = (
    "event_version", "sequence", "operation", "object_id", "object_hash", "previous_hash",
    "actor", "recipient", "occurred_at", "reason", "event_hash", "signatures",
)
RECEIPT_FIELDS = (
    "track", "network", "protocol_version", "object_id", "event_hash", "sequence", "role",
    "status", "observed_at", "details", "receipt_hash", "receipt_signature",
)
HYBRID_SUITE = "ed25519-mldsa44-v1"
SUITES = {"ed25519", "ecdsa-secp256r1-sha256", HYBRID_SUITE}
PROTOCOLS = {
    "memory": {"vdo-memory-register-v1"},
    "postgresql": {"vdo-sql-register-v1"},
    "fabric": {"vdo-fabric-chaincode-v1"},
    "scootercoin": {
        "vdo-scootercoin-anchor-v1",
        "vdo-scootercoin-transfer-v1",
        "vdo-postgresql-scootercoin-anchor-v1",
    },
}
_TIMESTAMP = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}Z\Z")


def require_object(value: Any, code: str = "invalid_object") -> dict[str, Any]:
    if not isinstance(value, dict):
        raise VerificationFailure(code, "A JSON object was expected.")
    return value


def exact_fields(value: Any, names: tuple[str, ...], code: str = "invalid_object") -> dict[str, Any]:
    result = require_object(value, code)
    if len(result) != len(names) or set(result) != set(names):
        raise VerificationFailure(code, "JSON fields do not exactly match the versioned schema.")
    return result


def required_string(value: dict[str, Any], name: str, code: str = "invalid_object") -> str:
    child = value.get(name)
    if not isinstance(child, str):
        raise VerificationFailure(code, f"Field {name} must be a string.")
    return child


def required_object(value: dict[str, Any], name: str, code: str = "invalid_object") -> dict[str, Any]:
    if name not in value or not isinstance(value[name], dict):
        raise VerificationFailure(code, f"Field {name} must be an object.")
    return value[name]


def required_array(value: dict[str, Any], name: str, code: str = "invalid_object") -> list[Any]:
    if name not in value or not isinstance(value[name], list):
        raise VerificationFailure(code, f"Field {name} must be an array.")
    return value[name]


def nullable_string(value: dict[str, Any], name: str, code: str = "invalid_object") -> str | None:
    child = value.get(name)
    if child is not None and not isinstance(child, str):
        raise VerificationFailure(code, f"Field {name} must be a string or null.")
    return child


def timestamp(value: Any, code: str = "invalid_object") -> datetime:
    if not isinstance(value, str) or not _TIMESTAMP.fullmatch(value):
        raise VerificationFailure(code, "Timestamp is not canonical UTC with milliseconds.")
    try:
        parsed = datetime.strptime(value, "%Y-%m-%dT%H:%M:%S.%fZ")
    except ValueError as exception:
        raise VerificationFailure(code, "Timestamp is not a valid calendar instant.") from exception
    return parsed.replace(tzinfo=timezone.utc)


def canonical_uuid(value: Any, code: str = "invalid_object", *, allow_nil: bool = False) -> str:
    if not isinstance(value, str):
        raise VerificationFailure(code, "UUID must be a string.")
    try:
        parsed = uuid.UUID(value)
    except (ValueError, AttributeError) as exception:
        raise VerificationFailure(code, "UUID is invalid.") from exception
    if str(parsed) != value or (not allow_nil and parsed.int == 0):
        raise VerificationFailure(code, "UUID must be lowercase canonical and non-nil.")
    return value


def parse_proof(value: Any) -> dict[str, Any]:
    """Read exact field sets and primitive container types before cryptographic validation."""

    proof = require_object(value)
    required_string(proof, "format")
    if proof["format"] != "vdo-proof-v1":
        raise VerificationFailure("unsupported_version", "Unsupported proof format.")
    exact_fields(proof, PROOF_FIELDS)
    canonical_uuid(proof["proof_id"])
    timestamp(proof["exported_at"])
    _parse_object(proof["object"])
    for event in required_array(proof, "history"):
        _parse_event(event)
    head = exact_fields(proof["head"], ("sequence", "event_hash", "state", "owner"))
    head["sequence"] = safe_integer(head["sequence"], "invalid_object")
    required_string(head, "event_hash")
    required_string(head, "state")
    _parse_key(head["owner"])
    for receipt in required_array(proof, "receipts"):
        _parse_receipt(receipt)
    _parse_key(proof["exporter"])
    required_string(proof, "proof_hash")
    _parse_signature(proof["proof_signature"])
    return proof


def _parse_object(value: Any) -> None:
    obj = require_object(value)
    required_string(obj, "format")
    if obj["format"] != "vdo-object-v1":
        raise VerificationFailure("unsupported_version", "Unsupported object format.")
    exact_fields(obj, OBJECT_FIELDS)
    canonical_uuid(obj["object_id"], allow_nil=True)
    _parse_key(obj["issuer"])
    _parse_key(obj["owner"])
    timestamp(obj["created_at"])
    require_object(obj["claims"])
    payload = obj["payload"]
    if payload is not None:
        exact_fields(payload, ("media_type", "digest", "size_bytes"))
        required_string(payload, "media_type")
        digest = exact_fields(payload["digest"], ("algorithm", "value"))
        required_string(digest, "algorithm")
        required_string(digest, "value")
        payload["size_bytes"] = safe_integer(payload["size_bytes"], "invalid_object")
    register = exact_fields(obj["register"], ("track", "network", "protocol_version"))
    for name in register:
        required_string(register, name)
    required_string(obj, "hash_algorithm")
    _parse_signature(obj["issuer_signature"])


def _parse_event(value: Any) -> None:
    event = exact_fields(value, EVENT_FIELDS, "invalid_event")
    event["event_version"] = safe_integer(event["event_version"], "invalid_event")
    if event["event_version"] != 1:
        raise VerificationFailure("unsupported_version", "Unsupported event version.")
    event["sequence"] = safe_integer(event["sequence"], "invalid_event")
    for name in ("operation", "object_hash", "event_hash"):
        required_string(event, name, "invalid_event")
    canonical_uuid(event["object_id"], "invalid_event", allow_nil=True)
    nullable_string(event, "previous_hash", "invalid_event")
    _parse_key(event["actor"], "invalid_event")
    if event["recipient"] is not None:
        _parse_key(event["recipient"], "invalid_event")
    timestamp(event["occurred_at"], "invalid_event")
    if event["reason"] is not None:
        reason = exact_fields(event["reason"], ("code", "text"), "invalid_event")
        required_string(reason, "code", "invalid_event")
        nullable_string(reason, "text", "invalid_event")
    for signature in required_array(event, "signatures", "invalid_event"):
        _parse_signature(signature, "invalid_event")


def _parse_receipt(value: Any) -> None:
    receipt = exact_fields(value, RECEIPT_FIELDS)
    for name in ("track", "network", "protocol_version", "event_hash", "role", "status", "receipt_hash"):
        required_string(receipt, name)
    canonical_uuid(receipt["object_id"], allow_nil=True)
    receipt["sequence"] = safe_integer(receipt["sequence"], "invalid_object")
    timestamp(receipt["observed_at"])
    require_object(receipt["details"])
    _parse_signature(receipt["receipt_signature"])


def _parse_key(value: Any, code: str = "invalid_object") -> None:
    key = exact_fields(value, ("key_id", "suite", "public_key"), code)
    for name in key:
        required_string(key, name, code)


def _parse_signature(value: Any, code: str = "invalid_object") -> None:
    signature = exact_fields(value, ("suite", "key_id", "value"), code)
    for name in signature:
        required_string(signature, name, code)


def validate_shape(proof: dict[str, Any]) -> None:
    obj = proof["object"]
    canonical_uuid(obj["object_id"])
    _validate_key(obj["issuer"])
    _validate_key(obj["owner"])
    if payload := obj["payload"]:
        if not payload["media_type"].strip():
            raise VerificationFailure("invalid_object", "Payload media type is blank.")
        _hash_algorithm(payload["digest"]["algorithm"])
        hash_bytes(payload["digest"]["value"])
    _validate_register(obj["register"])
    _hash_algorithm(obj["hash_algorithm"])
    _validate_signature(obj["issuer_signature"])
    _require_same_key_binding(obj["issuer"], obj["issuer_signature"], "invalid_object")

    history = proof["history"]
    if not 1 <= len(history) <= 10_000:
        raise VerificationFailure("invalid_event", "History length is outside the format limit.")
    for event in history:
        _validate_event(event)
    _validate_head(proof["head"])
    receipts = proof["receipts"]
    if not 1 <= len(receipts) <= 256:
        raise VerificationFailure("invalid_object", "Receipt count is outside the format limit.")
    for receipt in receipts:
        _validate_receipt(receipt)
    _validate_key(proof["exporter"])
    hash_bytes(proof["proof_hash"])
    _validate_signature(proof["proof_signature"])
    _require_same_key_binding(proof["exporter"], proof["proof_signature"], "invalid_object")


def _validate_event(event: dict[str, Any]) -> None:
    canonical_uuid(event["object_id"], "invalid_event")
    if event["operation"] not in {"issue", "transfer", "revoke"}:
        raise VerificationFailure("invalid_event", "Unknown operation.")
    hash_bytes(event["object_hash"], "invalid_event")
    if event["previous_hash"] is not None:
        hash_bytes(event["previous_hash"], "invalid_event")
    _validate_key(event["actor"], "invalid_event")
    if event["recipient"] is not None:
        _validate_key(event["recipient"], "invalid_event")
    reason = event["reason"]
    if reason is not None:
        if not reason["code"].strip():
            raise VerificationFailure("invalid_event", "Reason code is blank.")
        if reason["text"] is not None:
            units = len(reason["text"].encode("utf-16-le")) // 2
            if units > 1024:
                raise VerificationFailure("invalid_event", "Reason text is too long.")
    hash_bytes(event["event_hash"], "invalid_event")
    signatures = event["signatures"]
    if not 1 <= len(signatures) <= 16:
        raise VerificationFailure("invalid_event", "Event signature count is outside the format limit.")
    for signature in signatures:
        _validate_signature(signature, "invalid_event")
    if not any(_same_binding(event["actor"], item) for item in signatures):
        raise VerificationFailure("invalid_event", "The mandatory actor signature is missing.")


def _validate_receipt(receipt: dict[str, Any]) -> None:
    _validate_track_protocol(receipt["track"], receipt["protocol_version"])
    if not receipt["network"].strip():
        raise VerificationFailure("invalid_object", "Receipt network is blank.")
    canonical_uuid(receipt["object_id"])
    hash_bytes(receipt["event_hash"])
    if receipt["role"] not in {"authoritative", "anchor"}:
        raise VerificationFailure("invalid_object", "Receipt role is invalid.")
    if receipt["status"] not in {"pending", "final", "reorged"}:
        raise VerificationFailure("invalid_object", "Receipt status is invalid.")
    hash_bytes(receipt["receipt_hash"])
    _validate_signature(receipt["receipt_signature"])


def _validate_head(head: dict[str, Any]) -> None:
    hash_bytes(head["event_hash"])
    if head["state"] not in {"active", "revoked"}:
        raise VerificationFailure("invalid_object", "Head state is invalid.")
    _validate_key(head["owner"])


def _validate_key(key: dict[str, Any], code: str = "invalid_object") -> None:
    if key["suite"] not in SUITES:
        raise VerificationFailure("unsupported_algorithm", "Unknown signature suite.")
    public = b64u_decode(key["public_key"], code)
    if not public:
        raise VerificationFailure(code, "Public key is empty.")
    _validate_key_id(key["key_id"], code)
    if key["key_id"] != key_id(public):
        raise VerificationFailure(code, "Key ID does not match public key bytes.")


def _validate_signature(signature: dict[str, Any], code: str = "invalid_object") -> None:
    if signature["suite"] not in SUITES:
        raise VerificationFailure("unsupported_algorithm", "Unknown signature suite.")
    _validate_key_id(signature["key_id"], code)
    if not b64u_decode(signature["value"], code):
        raise VerificationFailure(code, "Signature is empty.")


def _validate_key_id(value: str, code: str) -> None:
    if not value.startswith("vdo-key:"):
        raise VerificationFailure(code, "Key ID has the wrong prefix.")
    hash_bytes(value[8:], code)


def _validate_register(register: dict[str, str]) -> None:
    _validate_track_protocol(register["track"], register["protocol_version"])
    if register["protocol_version"] == "vdo-postgresql-scootercoin-anchor-v1":
        raise VerificationFailure(
            "unsupported_version", "The SQL batch anchor protocol is receipt-only.",
        )
    if not register["network"].strip():
        raise VerificationFailure("invalid_object", "Register network is blank.")
    if register["track"] == "postgresql":
        canonical_uuid(register["network"], allow_nil=True)


def _validate_track_protocol(track: str, protocol: str) -> None:
    if track not in PROTOCOLS:
        raise VerificationFailure("invalid_object", "Unknown register track.")
    if protocol not in PROTOCOLS[track]:
        raise VerificationFailure("unsupported_version", "Unsupported receipt protocol version.")


def _hash_algorithm(value: str) -> None:
    if value != "sha-256":
        raise VerificationFailure("unsupported_algorithm", "Only sha-256 is supported.")


def _same_binding(reference: dict[str, str], signature: dict[str, str]) -> bool:
    return reference["key_id"] == signature["key_id"] and reference["suite"] == signature["suite"]


def _require_same_key_binding(reference: dict[str, str], signature: dict[str, str], code: str) -> None:
    if not _same_binding(reference, signature):
        raise VerificationFailure(code, "Signature is not bound to its key reference.")


def compute_hash(domain: str, value: dict[str, Any], *removed: str) -> bytes:
    return hashlib.sha256(domain.encode("ascii") + canonical_json(without(value, *removed))).digest()


def object_hash(proof: dict[str, Any]) -> bytes:
    return compute_hash("vdo-object-v1\0", proof["object"], "issuer_signature")


def event_hash(event: dict[str, Any]) -> bytes:
    return compute_hash("vdo-event-v1\0", event, "event_hash", "signatures")


def receipt_hash(receipt: dict[str, Any]) -> bytes:
    return compute_hash("vdo-receipt-v1\0", receipt, "receipt_hash", "receipt_signature")


def proof_hash(proof: dict[str, Any]) -> bytes:
    return compute_hash("vdo-proof-v1\0", proof, "proof_hash", "proof_signature")


def check_hash(encoded: str, expected: bytes, code: str) -> None:
    if not hmac.compare_digest(hash_bytes(encoded, code), expected):
        raise VerificationFailure(code, "Canonical hash binding does not match.")


def validate_history_and_receipts(
    proof: dict[str, Any], authorize_successor: Callable[[dict[str, Any], dict[str, Any]], bool],
) -> None:
    obj = proof["object"]
    history = proof["history"]
    owner = obj["owner"]
    state = "active"
    expected_object_hash = object_hash(proof)
    for index, event in enumerate(history):
        if event["sequence"] != index or event["object_id"] != obj["object_id"]:
            raise VerificationFailure("invalid_event", "History sequence or object binding is invalid.")
        check_hash(event["object_hash"], expected_object_hash, "invalid_event")
        check_hash(event["event_hash"], event_hash(event), "invalid_event")
        if state != "active":
            raise VerificationFailure("invalid_event", "An event follows terminal revoke.")
        if index == 0:
            if (event["operation"] != "issue" or event["previous_hash"] is not None or
                    event["actor"] != obj["issuer"] or event["recipient"] != obj["owner"]):
                raise VerificationFailure("invalid_event", "History does not start with the object issue.")
            continue
        if event["previous_hash"] != history[index - 1]["event_hash"]:
            raise VerificationFailure("invalid_event", "Event predecessor is invalid.")
        if event["operation"] == "transfer":
            if event["actor"] != owner or event["recipient"] is None:
                raise VerificationFailure("invalid_event", "Transfer actor or recipient is invalid.")
            owner = event["recipient"]
        elif event["operation"] == "revoke":
            if ((event["actor"] != obj["issuer"] and not authorize_successor(obj, event)) or
                    event["recipient"] is not None or event["reason"] is None or
                    not event["reason"]["code"].strip()):
                raise VerificationFailure("invalid_event", "Revoke actor, recipient, or reason is invalid.")
            state = "revoked"
        else:
            raise VerificationFailure("invalid_event", "Only event zero may be issue.")
    last = history[-1]
    derived_head = {"sequence": last["sequence"], "event_hash": last["event_hash"], "state": state, "owner": owner}
    if proof["head"] != derived_head:
        raise VerificationFailure("invalid_event", "Declared head differs from replay.")

    final_head = False
    for receipt in proof["receipts"]:
        check_hash(receipt["receipt_hash"], receipt_hash(receipt), "invalid_object")
        sequence = receipt["sequence"]
        if receipt["object_id"] != obj["object_id"] or not 0 <= sequence < len(history):
            raise VerificationFailure("invalid_object", "Receipt does not reference embedded history.")
        if receipt["event_hash"] != history[sequence]["event_hash"]:
            raise VerificationFailure("invalid_object", "Receipt event linkage is invalid.")
        if receipt["role"] != "authoritative":
            continue
        register = obj["register"]
        if any(receipt[name] != register[name] for name in ("track", "network", "protocol_version")):
            raise VerificationFailure("invalid_object", "Authoritative receipt differs from object register.")
        if (sequence == last["sequence"] and receipt["event_hash"] == last["event_hash"] and
                receipt["status"] == "final"):
            final_head = True
    if not final_head:
        raise VerificationFailure("not_final", "A final authoritative head receipt is required.")
    check_hash(proof["proof_hash"], proof_hash(proof), "invalid_object")
