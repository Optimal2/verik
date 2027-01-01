# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import sys

import pytest
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.asymmetric.utils import decode_dss_signature

TOOLS = Path(__file__).resolve().parents[2]
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))

from pyverify.crypto import _P256_ORDER, _verify_signature  # noqa: E402
from pyverify.errors import VerificationFailure  # noqa: E402
from pyverify.jsoncodec import JsonNumber, b64u_encode, canonical_json, key_id, parse_json  # noqa: E402
from pyverify.scootercoin import verify_merkle  # noqa: E402
from pyverify.scootercoin_regtest import verify_regtest_anchor  # noqa: E402


@pytest.mark.parametrize(("token", "expected"), [
    ("0", "0"),
    ("-0", "0"),
    ("1.0", "1"),
    ("1e0", "1"),
    ("1e20", "100000000000000000000"),
    ("1e21", "1e+21"),
    ("1e-6", "0.000001"),
    ("1e-7", "1e-7"),
    ("333333333.33333329", "333333333.3333333"),
])
def test_jcs_number_rendering(token: str, expected: str) -> None:
    assert canonical_json(JsonNumber(token)) == expected.encode("ascii")


def test_jcs_sorts_utf16_units_and_uses_minimal_escapes() -> None:
    value = parse_json(br'{"\ue000":1,"\ud83d\ude00":2,"x":"\u0000\n"}', maximum_depth=8)
    expected = (b'{"x":"' + br'\u0000\n' + b'","' + "😀".encode("utf-8") +
                b'":2,"' + bytes.fromhex("ee8080") + b'":1}')
    assert canonical_json(value) == expected


def test_merkle_branch_limit_and_complete_index_consumption() -> None:
    zero = "00" * 32
    root = hashlib.sha256(hashlib.sha256(bytes(64)).digest()).hexdigest()
    assert verify_merkle(zero, [zero], 1, root)
    assert not verify_merkle(zero, [zero], 2, root)
    assert not verify_merkle(zero, [zero] * 21, 0, root)


@pytest.mark.parametrize("public", [
    bytes([1]) + bytes(31),
    bytes([0xee]) + bytes([0xff]) * 30 + bytes([0x7f]),
], ids=["identity", "noncanonical-identity"])
def test_ed25519_rejects_small_order_and_noncanonical_public_keys(public: bytes) -> None:
    reference = {"key_id": key_id(public), "suite": "ed25519", "public_key": b64u_encode(public)}
    forged = {"key_id": reference["key_id"], "suite": "ed25519", "value": b64u_encode(bytes([1]) + bytes(63))}
    with pytest.raises(VerificationFailure) as caught:
        _verify_signature(reference, forged, b"vdo-event-signature-v1\0" + bytes(32))
    assert caught.value.code == "invalid_signature"


def test_p256_is_raw_point_and_low_s_p1363() -> None:
    private = ec.generate_private_key(ec.SECP256R1())
    public = private.public_key().public_bytes(
        serialization.Encoding.X962,
        serialization.PublicFormat.UncompressedPoint,
    )
    message = b"vdo-event-signature-v1\0" + bytes(range(32))
    der = private.sign(message, ec.ECDSA(hashes.SHA256()))
    r, s = decode_dss_signature(der)
    s = min(s, _P256_ORDER - s)
    signature = r.to_bytes(32, "big") + s.to_bytes(32, "big")
    reference = {"key_id": key_id(public), "suite": "ecdsa-secp256r1-sha256", "public_key": b64u_encode(public)}
    signed = {"key_id": reference["key_id"], "suite": reference["suite"], "value": b64u_encode(signature)}
    _verify_signature(reference, signed, message)
    high_s = r.to_bytes(32, "big") + (_P256_ORDER - s).to_bytes(32, "big")
    signed["value"] = b64u_encode(high_s)
    if s != _P256_ORDER - s:
        with pytest.raises(VerificationFailure) as caught:
            _verify_signature(reference, signed, message)
        assert caught.value.code == "invalid_signature"


def _regtest_anchor_case() -> tuple[dict, dict, bytes]:
    vector_path = (TOOLS.parent / "tests" / "Vdo.Register.ScooterCoin.Node.Tests" /
                   "TestVectors" / "regtest-height-111.json")
    vector = json.loads(vector_path.read_text(encoding="utf-8"))
    raw_header = bytes.fromhex(vector["block_header_hex"])
    event_hash = b64u_encode(bytes.fromhex(vector["event_hash_hex"]))
    number = lambda value: JsonNumber(str(value))
    details = {
        "chain_id": "regtest",
        "genesis_hash": "00" * 32,
        "raw_transaction": b64u_encode(bytes.fromhex(vector["raw_transaction_hex"])),
        "txid": vector["target_txid"],
        "output_index": number(1),
        "block_header": {
            "version": number(int.from_bytes(raw_header[:4], "little", signed=True)),
            "previous_block_hash": raw_header[4:36][::-1].hex(),
            "merkle_root": vector["merkle_root"],
            "time": number(int.from_bytes(raw_header[68:72], "little")),
            "height": number(vector["block_height"]),
        },
        "block_hash": vector["block_hash"],
        "block_height": number(vector["block_height"]),
        "merkle_branch": [vector["transactions"][0]],
        "merkle_index": number(1),
        "confirmation_depth": number(2),
        "required_confirmation_depth": number(2),
        "observed_tip_hash": vector["block_hash"],
        "batch_id": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
        "batch_root": event_hash,
        "first_register_sequence": number(1),
        "last_register_sequence": number(1),
        "batch_event_count": number(1),
        "batch_merkle_index": number(0),
        "batch_merkle_branch": [],
    }
    event = {"event_hash": event_hash}
    proof = {
        "object": {"register": {"track": "postgresql", "protocol_version": "vdo-sql-register-v1"}},
        "history": [event],
    }
    receipt = {
        "network": "regtest",
        "protocol_version": "vdo-postgresql-scootercoin-anchor-v1",
        "role": "anchor",
        "status": "final",
        "sequence": 0,
        "event_hash": event_hash,
        "details": details,
    }
    return proof, receipt, raw_header


def test_regtest_batch_anchor_recomputes_wire_transaction_extended_header_and_both_merkle_levels() -> None:
    proof, receipt, raw_header = _regtest_anchor_case()
    check = verify_regtest_anchor(proof, receipt, raw_header)
    assert check["commitment_matches"] is True
    assert check["inclusion_path_valid"] is True
    assert check["header_hash_valid"] is True
    assert check["batch_inclusion_path_valid"] is True

    with pytest.raises(VerificationFailure) as caught:
        verify_regtest_anchor(proof, receipt, None)
    assert caught.value.code == "invalid_arguments"

    damaged_header = bytes([raw_header[0] ^ 1]) + raw_header[1:]
    with pytest.raises(VerificationFailure) as caught:
        verify_regtest_anchor(proof, receipt, damaged_header)
    assert caught.value.code == "invalid_anchor_header"
