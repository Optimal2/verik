# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Independent Python verification of the hybrid profile and its fail-closed fallback rules."""

import json
from pathlib import Path

import pytest

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives.asymmetric import ed25519
from cryptography.hazmat.primitives.asymmetric.mldsa import MLDSA44PrivateKey
from tools.pyverify.__main__ import main
from tools.pyverify.crypto import MLDSA44PublicKey, _verify_signature
from tools.pyverify.errors import EXIT_CODES, VerificationFailure
from tools.pyverify.jsoncodec import b64u_decode, b64u_encode, key_id
from tools.pyverify.model import HYBRID_SUITE
from tools.pyverify.verifier import verify


ROOT = Path(__file__).resolve().parents[3]
VECTORS = ROOT / "test-vectors" / "offline" / "hybrid"


def test_hybrid_export_is_valid_in_the_independent_python_verifier() -> None:
    report = verify(
        VECTORS / "hybrid.vdo-proof.json",
        VECTORS / "trust-archive.json",
        payload_path=VECTORS / "payload.bin",
    )

    assert report["result"] == "VALID_AS_EXPORTED"
    assert report["payload_checked"] is True


def test_missing_mandatory_ml_dsa_component_is_invalid_in_python(tmp_path: Path) -> None:
    value = json.loads((VECTORS / "hybrid.vdo-proof.json").read_text(encoding="utf-8"))
    signature = value["proof_signature"]
    raw = b64u_decode(signature["value"])
    signature["value"] = b64u_encode(raw[:64])
    proof_path = tmp_path / "missing-mldsa.vdo-proof.json"
    proof_path.write_text(json.dumps(value), encoding="utf-8")

    with pytest.raises(VerificationFailure) as failure:
        verify(proof_path, VECTORS / "trust-archive.json")

    assert failure.value.code == "invalid_signature"


def test_missing_python_ml_dsa_support_never_falls_back_to_classical(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr("tools.pyverify.crypto.MLDSA44PublicKey", None)

    with pytest.raises(VerificationFailure) as failure:
        verify(VECTORS / "hybrid.vdo-proof.json", VECTORS / "trust-archive.json")

    assert failure.value.code == "unsupported_algorithm"
    assert "classical fallback is forbidden" in str(failure.value)


def test_nist_acvp_ml_dsa_44_known_answer_in_python() -> None:
    vector = json.loads((ROOT / "test-vectors" / "crypto" / "mldsa44-acvp-sigver.json").read_text(encoding="utf-8"))
    assert vector["source"].startswith("NIST ACVP")
    public = MLDSA44PublicKey.from_public_bytes(bytes.fromhex(vector["public_key_hex"]))
    message = bytes.fromhex(vector["message_hex"])
    context = bytes.fromhex(vector["context_hex"])
    signature = bytearray.fromhex(vector["signature_hex"])

    public.verify(signature, message, context=context)
    signature[0] ^= 1
    with pytest.raises(InvalidSignature):
        public.verify(signature, message, context=context)


def _new_hybrid_key() -> tuple[dict[str, str], ed25519.Ed25519PrivateKey, MLDSA44PrivateKey]:
    classical = ed25519.Ed25519PrivateKey.generate()
    ml_dsa = MLDSA44PrivateKey.generate()
    public = classical.public_key().public_bytes_raw() + ml_dsa.public_key().public_bytes_raw()
    reference = {"key_id": key_id(public), "suite": HYBRID_SUITE, "public_key": b64u_encode(public)}
    return reference, classical, ml_dsa


def _proof_preimage(marker: int) -> bytes:
    return b"vdo-proof-signature-v1\0" + bytes([marker]) * 32


def _sign_hybrid_proof(
        reference: dict[str, str], classical: ed25519.Ed25519PrivateKey,
        ml_dsa: MLDSA44PrivateKey, preimage: bytes) -> dict[str, str]:
    hybrid_input = (
        b"vdo-hybrid-signature-v1\0" + HYBRID_SUITE.encode("ascii") + b"\0" +
        reference["key_id"].encode("ascii") + b"\0" + preimage
    )
    signature = classical.sign(hybrid_input) + ml_dsa.sign(hybrid_input, context=b"")
    assert len(signature) == 2484
    return {"key_id": reference["key_id"], "suite": HYBRID_SUITE, "value": b64u_encode(signature)}


def _require_invalid_signature(reference: dict[str, str], signature: dict[str, str], preimage: bytes) -> None:
    with pytest.raises(VerificationFailure) as failure:
        _verify_signature(reference, signature, preimage)
    assert failure.value.code == "invalid_signature"


def test_corrupted_ml_dsa_component_with_exact_composite_length_is_rejected() -> None:
    reference, classical, ml_dsa = _new_hybrid_key()
    preimage = _proof_preimage(1)
    signature = _sign_hybrid_proof(reference, classical, ml_dsa, preimage)
    _verify_signature(reference, signature, preimage)
    raw = bytearray(b64u_decode(signature["value"]))
    raw[64] ^= 1
    assert len(raw) == 2484
    signature["value"] = b64u_encode(raw)

    _require_invalid_signature(reference, signature, preimage)


def test_corrupted_ed25519_component_with_exact_composite_length_is_rejected() -> None:
    reference, classical, ml_dsa = _new_hybrid_key()
    preimage = _proof_preimage(1)
    signature = _sign_hybrid_proof(reference, classical, ml_dsa, preimage)
    _verify_signature(reference, signature, preimage)
    raw = bytearray(b64u_decode(signature["value"]))
    # Change S, not R: point and scalar canonicality checks still pass, so Ed25519 verification must reject it.
    raw[32] ^= 1
    assert len(raw) == 2484
    signature["value"] = b64u_encode(raw)

    _require_invalid_signature(reference, signature, preimage)


def test_valid_ed25519_component_spliced_with_ml_dsa_from_another_proof_is_rejected() -> None:
    reference, classical, ml_dsa = _new_hybrid_key()
    first_preimage = _proof_preimage(1)
    second_preimage = _proof_preimage(2)
    first = _sign_hybrid_proof(reference, classical, ml_dsa, first_preimage)
    second = _sign_hybrid_proof(reference, classical, ml_dsa, second_preimage)
    _verify_signature(reference, first, first_preimage)
    _verify_signature(reference, second, second_preimage)
    first_raw = b64u_decode(first["value"])
    second_raw = b64u_decode(second["value"])
    spliced = first_raw[:64] + second_raw[64:]
    assert len(spliced) == 2484
    first["value"] = b64u_encode(spliced)

    _require_invalid_signature(reference, first, first_preimage)


@pytest.mark.parametrize(
    ("proof_kind", "policy", "expected_error"),
    [
        ("classical", "allow-hybrid", None),
        ("hybrid", "allow-hybrid", None),
        ("classical", "classical-only", None),
        ("hybrid", "classical-only", "unsupported_algorithm"),
        ("classical", "require-hybrid", "unsupported_algorithm"),
        ("hybrid", "require-hybrid", None),
    ],
)
def test_signature_policy_option_matches_dotnet_for_classical_and_hybrid_proofs(
        proof_kind: str, policy: str, expected_error: str | None,
        capsys: pytest.CaptureFixture[str]) -> None:
    directory = VECTORS if proof_kind == "hybrid" else ROOT / "test-vectors" / "offline"
    proof_name = "hybrid.vdo-proof.json" if proof_kind == "hybrid" else "active.vdo-proof.json"

    exit_code = main([
        str(directory / proof_name), "--trust", str(directory / "trust-archive.json"),
        "--signature-policy", policy,
    ])
    report = json.loads(capsys.readouterr().out)

    assert exit_code == (0 if expected_error is None else EXIT_CODES[expected_error])
    assert report["error_code"] == expected_error
    assert report["result"] == ("VALID_AS_EXPORTED" if expected_error is None else "INVALID")


def test_unknown_or_duplicate_signature_policy_is_invalid_arguments(capsys: pytest.CaptureFixture[str]) -> None:
    proof = VECTORS / "hybrid.vdo-proof.json"
    trust = VECTORS / "trust-archive.json"
    for extra in (["--signature-policy", "automatic"], ["--signature-policy", "allow-hybrid"] * 2):
        assert main([str(proof), "--trust", str(trust), *extra]) == EXIT_CODES["invalid_arguments"]
        assert json.loads(capsys.readouterr().out)["error_code"] == "invalid_arguments"
