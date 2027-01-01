# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Domain-separated Ed25519 and canonical P-256 signature verification."""

from __future__ import annotations

from datetime import datetime
from typing import Any

from cryptography.exceptions import InvalidSignature, UnsupportedAlgorithm
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec, ed25519
try:
    from cryptography.hazmat.primitives.asymmetric.mldsa import MLDSA44PublicKey
except ImportError:  # cryptography before 49 reports the profile as unsupported below.
    MLDSA44PublicKey = None  # type: ignore[assignment,misc]
from cryptography.hazmat.primitives.asymmetric.utils import encode_dss_signature

from .errors import VerificationFailure
from .jsoncodec import b64u_decode, hash_bytes, key_id
from .model import HYBRID_SUITE, event_hash, object_hash, proof_hash, receipt_hash, timestamp
from .trust import TrustArchive


_P256_ORDER = int("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", 16)
_ED25519_ORDER = 2**252 + 27742317777372353535851937790883648493
_ED25519_FIELD = 2**255 - 19
_ED25519_D = -121665 * pow(121666, _ED25519_FIELD - 2, _ED25519_FIELD) % _ED25519_FIELD
_ED25519_SQRT_M1 = pow(2, (_ED25519_FIELD - 1) // 4, _ED25519_FIELD)


def verify_preimages(proof: dict[str, Any], archive: TrustArchive) -> None:
    obj = proof["object"]
    network = obj["register"]["network"]
    _verify_signature(obj["issuer"], obj["issuer_signature"], b"vdo-object-signature-v1\0" + object_hash(proof))
    archive.resolve_reference(obj["issuer"], "issuer", network, timestamp(obj["created_at"]))

    for event in proof["history"]:
        actor = event["actor"]
        actor_count = 0
        for signature in event["signatures"]:
            is_actor = (signature["key_id"] == actor["key_id"] and signature["suite"] == actor["suite"])
            if is_actor:
                actor_count += 1
                reference = actor
            else:
                reference = archive.resolve_signature(
                    signature, None, network, timestamp(event["occurred_at"]),
                )
            _verify_signature(reference, signature, b"vdo-event-signature-v1\0" + hash_bytes(event["event_hash"], "invalid_event"))
        if actor_count != 1:
            raise VerificationFailure("invalid_signature", "Exactly one unambiguous actor signature is required.")
        role = "issuer" if event["operation"] in {"issue", "revoke"} else "owner"
        archive.resolve_reference(actor, role, network, timestamp(event["occurred_at"]))

    for receipt in proof["receipts"]:
        signature = receipt["receipt_signature"]
        trusted = archive.resolve_signature(
            signature, "register", receipt["network"], timestamp(receipt["observed_at"]),
        )
        reference = {name: trusted[name] for name in ("key_id", "suite", "public_key")}
        _verify_signature(reference, signature, b"vdo-receipt-signature-v1\0" + hash_bytes(receipt["receipt_hash"]))

    _verify_signature(proof["exporter"], proof["proof_signature"], b"vdo-proof-signature-v1\0" + proof_hash(proof))
    archive.resolve_reference(proof["exporter"], "exporter", network, timestamp(proof["exported_at"]))


def _verify_signature(reference: dict[str, str], signature: dict[str, str], preimage: bytes) -> None:
    suite = signature["suite"]
    if suite not in {"ed25519", "ecdsa-secp256r1-sha256", HYBRID_SUITE}:
        raise VerificationFailure("unsupported_algorithm", "Unknown signature suite.")
    if reference["suite"] != suite:
        raise VerificationFailure("unsupported_algorithm", "Suite substitution is not allowed.")
    public = b64u_decode(reference["public_key"], "invalid_signature")
    expected_id = key_id(public)
    if reference["key_id"] != expected_id or signature["key_id"] != expected_id:
        raise VerificationFailure("invalid_signature", "Signature and reference key IDs are not exact.")
    signature_bytes = b64u_decode(signature["value"], "invalid_signature")
    try:
        if suite == HYBRID_SUITE:
            if MLDSA44PublicKey is None:
                raise VerificationFailure(
                    "unsupported_algorithm",
                    "The hybrid ML-DSA-44 profile requires cryptography 49 or later; classical fallback is forbidden.",
                )
            if len(public) != 1344 or len(signature_bytes) != 2484:
                raise VerificationFailure(
                    "invalid_signature", "Both Ed25519 and ML-DSA-44 hybrid components are required with exact lengths.",
                )
            classical_public = public[:32]
            hybrid_preimage = (
                b"vdo-hybrid-signature-v1\0" + suite.encode("ascii") + b"\0" +
                reference["key_id"].encode("ascii") + b"\0" + preimage
            )
            _validate_ed25519_point(classical_public)
            _validate_ed25519_point(signature_bytes[:32])
            if int.from_bytes(signature_bytes[32:64], "little") >= _ED25519_ORDER:
                raise VerificationFailure("invalid_signature", "Ed25519 scalar S is not canonical.")
            ed25519.Ed25519PublicKey.from_public_bytes(classical_public).verify(signature_bytes[:64], hybrid_preimage)
            MLDSA44PublicKey.from_public_bytes(public[32:]).verify(signature_bytes[64:], hybrid_preimage)
            return
        if suite == "ed25519":
            if len(public) != 32 or len(signature_bytes) != 64:
                raise VerificationFailure("invalid_signature", "Ed25519 key or signature length is invalid.")
            _validate_ed25519_point(public)
            _validate_ed25519_point(signature_bytes[:32])
            if int.from_bytes(signature_bytes[32:], "little") >= _ED25519_ORDER:
                raise VerificationFailure("invalid_signature", "Ed25519 scalar S is not canonical.")
            ed25519.Ed25519PublicKey.from_public_bytes(public).verify(signature_bytes, preimage)
            return
        if len(public) != 65 or public[0] != 4 or len(signature_bytes) != 64:
            raise VerificationFailure("invalid_signature", "P-256 key or P1363 signature length is invalid.")
        r = int.from_bytes(signature_bytes[:32], "big")
        s = int.from_bytes(signature_bytes[32:], "big")
        if not 0 < r < _P256_ORDER or not 0 < s <= _P256_ORDER // 2:
            raise VerificationFailure("invalid_signature", "P-256 signature is not non-zero low-S P1363.")
        verifier = ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), public)
        verifier.verify(encode_dss_signature(r, s), preimage, ec.ECDSA(hashes.SHA256()))
    except VerificationFailure:
        raise
    except UnsupportedAlgorithm as exception:
        raise VerificationFailure(
            "unsupported_algorithm", "ML-DSA-44 is unsupported by this Python backend; classical fallback is forbidden.",
        ) from exception
    except (InvalidSignature, ValueError, TypeError) as exception:
        raise VerificationFailure("invalid_signature", "Signature or public key is mathematically invalid.") from exception


def _validate_ed25519_point(encoded: bytes) -> None:
    """Reject non-canonical points and the small-order torsion subgroup."""
    p = _ED25519_FIELD
    sign = encoded[31] >> 7
    y = int.from_bytes(encoded, "little") & ((1 << 255) - 1)
    if y >= p:
        raise VerificationFailure("invalid_signature", "Ed25519 point has a non-canonical y coordinate.")
    y_squared = y * y % p
    x_squared = (y_squared - 1) * pow(_ED25519_D * y_squared + 1, p - 2, p) % p
    x = pow(x_squared, (p + 3) // 8, p)
    if (x * x - x_squared) % p != 0:
        x = x * _ED25519_SQRT_M1 % p
    if (x * x - x_squared) % p != 0 or (x == 0 and sign != 0):
        raise VerificationFailure("invalid_signature", "Ed25519 point is not on the curve or has a non-canonical sign.")
    if x & 1 != sign:
        x = p - x
    point = (x, y, 1, x * y % p)
    for _ in range(3):
        point = _ed25519_add(point, point)
    px, py, pz, _pt = point
    if px % p == 0 and (py - pz) % p == 0:
        raise VerificationFailure("invalid_signature", "Ed25519 small-order points are not accepted.")


def _ed25519_add(first: tuple[int, int, int, int], second: tuple[int, int, int, int]) -> tuple[int, int, int, int]:
    """Extended-coordinate addition for -x^2 + y^2 = 1 + d*x^2*y^2."""
    p = _ED25519_FIELD
    x1, y1, z1, t1 = first
    x2, y2, z2, t2 = second
    a = (y1 - x1) * (y2 - x2) % p
    b = (y1 + x1) * (y2 + x2) % p
    c = 2 * _ED25519_D * t1 * t2 % p
    d = 2 * z1 * z2 % p
    e = b - a
    f = d - c
    g = d + c
    h = b + a
    return e * f % p, g * h % p, f * g % p, e * h % p
