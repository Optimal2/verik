# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Top-level, fail-closed offline verification pipeline."""

from __future__ import annotations

import hashlib
import hmac
import os
from pathlib import Path
from typing import Any

from .crypto import verify_preimages
from .errors import VerificationFailure
from .fabric import MspArchive, verify_fabric
from .jsoncodec import hash_bytes, parse_json
from .model import HYBRID_SUITE, parse_proof, validate_history_and_receipts, validate_shape
from .profiles import verify_memory, verify_postgresql
from .scootercoin import verify_event_linkage, verify_scootercoin
from .trust import TrustArchive


MAX_PROOF_BYTES = 16 * 1024 * 1024
MAX_ARCHIVE_BYTES = 1024 * 1024
SIGNATURE_POLICIES = {"allow-hybrid", "classical-only", "require-hybrid"}


def verify(proof_path: str | os.PathLike[str], trust_path: str | os.PathLike[str], *,
           payload_path: str | os.PathLike[str] | None = None,
           msp_path: str | os.PathLike[str] | None = None,
           raw_header_path: str | os.PathLike[str] | None = None,
           signature_policy: str = "allow-hybrid") -> dict[str, Any]:
    """Verify local inputs without network or subprocess access and return a stable report."""

    if signature_policy not in SIGNATURE_POLICIES:
        raise VerificationFailure("invalid_arguments", "Unknown signature policy.")
    proof_data = _read_file(proof_path, MAX_PROOF_BYTES)
    proof = parse_proof(parse_json(proof_data, maximum_depth=64))
    archive = TrustArchive(parse_json(
        _read_file(trust_path, MAX_ARCHIVE_BYTES), maximum_depth=32, string_limit=None, array_limit=None,
    ))
    needs_msp = (proof["object"]["register"]["track"] == "fabric" or
                 any(item["track"] == "fabric" for item in proof["receipts"]))
    if needs_msp != (msp_path is not None):
        raise VerificationFailure("invalid_arguments", "Fabric MSP archive is required exactly for Fabric proofs.")
    msp = MspArchive(parse_json(
        _read_file(msp_path, MAX_ARCHIVE_BYTES), maximum_depth=64, string_limit=None, array_limit=None,
    )) if msp_path is not None else None
    needs_raw_header = any(
        item["track"] == "scootercoin" and item["network"] == "regtest" for item in proof["receipts"]
    )
    if needs_raw_header != (raw_header_path is not None):
        raise VerificationFailure(
            "invalid_arguments", "A separate raw ScooterCoin header is required exactly for regtest proofs.",
        )
    raw_header = _read_file(raw_header_path, 65_655) if raw_header_path is not None else None

    verify_event_linkage(proof)
    validate_shape(proof)
    _validate_signature_policy(proof, signature_policy)
    try:
        validate_history_and_receipts(proof, archive.is_authorized_issuer_successor)
    except VerificationFailure as exception:
        if (exception.code == "invalid_event" and
                not archive.contains_exact_key(proof["object"]["issuer"])):
            raise VerificationFailure(
                "invalid_signature", "History event zero requires its exact trusted issuer key.",
            ) from exception
        raise
    verify_preimages(proof, archive)
    if msp is not None:
        verify_fabric(proof, msp)
    verify_memory([item for item in proof["receipts"] if item["track"] == "memory"])
    verify_postgresql(proof, [item for item in proof["receipts"] if item["track"] == "postgresql"])
    anchor_checks = verify_scootercoin(proof, raw_header)
    if payload_path is not None:
        _verify_payload(payload_path, proof["object"]["payload"])
    return {
        "result": "VALID_AS_EXPORTED",
        "error_code": None,
        "object_id": proof["object"]["object_id"],
        "state": proof["head"]["state"],
        "head_sequence": proof["head"]["sequence"],
        "head_event_hash": proof["head"]["event_hash"],
        "exported_at": proof["exported_at"],
        "trust_archive_version": archive.version,
        "payload_checked": payload_path is not None,
        "current_register_state_checked": False,
        "anchor_checks": anchor_checks,
        "current_best_chain_checked": False if anchor_checks else None,
    }


def _validate_signature_policy(proof: dict[str, Any], policy: str) -> None:
    signatures = [proof["object"]["issuer_signature"], proof["proof_signature"]]
    for event in proof["history"]:
        signatures.extend(event["signatures"])
    signatures.extend(receipt["receipt_signature"] for receipt in proof["receipts"])
    for signature in signatures:
        hybrid = signature["suite"] == HYBRID_SUITE
        if hybrid and policy == "classical-only":
            raise VerificationFailure(
                "unsupported_algorithm", "The verifier policy does not allow the hybrid signature profile.",
            )
        if not hybrid and policy == "require-hybrid":
            raise VerificationFailure(
                "unsupported_algorithm", "The verifier policy requires the hybrid signature profile for every signature.",
            )


def _read_file(path: str | os.PathLike[str] | None, maximum: int) -> bytes:
    if path is None:
        raise VerificationFailure("input_unavailable", "Input path is absent.")
    try:
        size = os.stat(path).st_size
        if size > maximum:
            raise VerificationFailure("input_too_large", "Input exceeds its byte limit.")
        data = Path(path).read_bytes()
        if len(data) > maximum:
            raise VerificationFailure("input_too_large", "Input exceeds its byte limit.")
        return data
    except VerificationFailure:
        raise
    except (OSError, ValueError, TypeError) as exception:
        raise VerificationFailure("input_unavailable", "Input file cannot be read.") from exception


def _verify_payload(path: str | os.PathLike[str], expected: dict[str, Any] | None) -> None:
    if expected is None:
        raise VerificationFailure("payload_mismatch", "Object has no payload binding.")
    try:
        size = os.stat(path).st_size
        if size != expected["size_bytes"]:
            raise VerificationFailure("payload_mismatch", "Payload size differs from the signed binding.")
        digest = hashlib.sha256()
        with Path(path).open("rb") as stream:
            while block := stream.read(1024 * 1024):
                digest.update(block)
        if not hmac.compare_digest(digest.digest(), hash_bytes(expected["digest"]["value"])):
            raise VerificationFailure("payload_mismatch", "Payload hash differs from the signed binding.")
    except VerificationFailure:
        raise
    except (OSError, ValueError, TypeError) as exception:
        raise VerificationFailure("input_unavailable", "Payload file cannot be read.") from exception
