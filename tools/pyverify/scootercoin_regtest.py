# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Offline ScooterCoin Core regtest anchor verification with a separate raw block header."""

from __future__ import annotations

import hashlib
import struct
from typing import Any

from .errors import VerificationFailure
from .jsoncodec import JsonNumber, b64u_decode
from .model import canonical_uuid, exact_fields


ANCHOR = "vdo-scootercoin-anchor-v1"
BATCH = "vdo-postgresql-scootercoin-anchor-v1"
COMMON_FIELDS = (
    "chain_id", "genesis_hash", "raw_transaction", "txid", "output_index", "block_header",
    "block_hash", "block_height", "merkle_branch", "merkle_index", "confirmation_depth",
    "required_confirmation_depth", "observed_tip_hash",
)
BATCH_FIELDS = (
    "batch_id", "batch_root", "first_register_sequence", "last_register_sequence",
    "batch_event_count", "batch_merkle_index", "batch_merkle_branch",
)
HEADER_FIELDS = ("version", "previous_block_hash", "merkle_root", "time", "height")


def verify_regtest_anchor(proof: dict[str, Any], receipt: dict[str, Any],
                          raw_header: bytes | None) -> dict[str, Any]:
    """Verify one final anchor or SQL batch anchor without trusting a node."""

    if raw_header is None:
        raise VerificationFailure("invalid_arguments", "Regtest proofs require --raw-header.")
    protocol = receipt["protocol_version"]
    is_batch = protocol == BATCH
    if protocol not in {ANCHOR, BATCH}:
        raise VerificationFailure("unsupported_version", "Real-node object outputs are not supported.")
    if (receipt["network"] != "regtest" or receipt["role"] != "anchor" or receipt["status"] != "final" or
            is_batch and (proof["object"]["register"]["track"] != "postgresql" or
                          proof["object"]["register"]["protocol_version"] != "vdo-sql-register-v1")):
        raise _malformed()

    details = exact_fields(receipt["details"], COMMON_FIELDS + (BATCH_FIELDS if is_batch else ()))
    if (_text(details, "chain_id") != "regtest" or _hash(_text(details, "genesis_hash")) is None or
            _hash(_text(details, "observed_tip_hash")) is None):
        raise _malformed()
    depth = _integer(details, "confirmation_depth")
    required_depth = _integer(details, "required_confirmation_depth")
    if required_depth < 1 or depth < required_depth or _integer(details, "output_index") != 1:
        raise _malformed()

    raw_transaction = b64u_decode(_text(details, "raw_transaction"), "malformed_anchor_receipt")
    transaction_id, outputs = _parse_transaction(raw_transaction)
    if transaction_id != _text(details, "txid"):
        raise _malformed()
    committed = (_text(details, "batch_root") if is_batch else proof["history"][receipt["sequence"]]["event_hash"])
    committed_bytes = b64u_decode(committed, "malformed_anchor_receipt")
    if len(committed_bytes) != 32:
        raise _malformed()
    expected = ANCHOR.encode("ascii") + b"\0" + committed_bytes
    data_outputs = [output for output in outputs if output[1].startswith(b"\x6a")]
    if (len(outputs) != 2 or len(data_outputs) != 1 or data_outputs[0] != outputs[1] or
            outputs[0][0] <= 0 or outputs[1][0] != 0 or _pushdata(outputs[1][1]) != expected):
        raise VerificationFailure("invalid_anchor_commitment", "Regtest anchor output does not match the commitment.")

    header_value = exact_fields(details["block_header"], HEADER_FIELDS)
    header = _parse_header(raw_header)
    if (header["version"] != _integer(header_value, "version") or
            header["previous_block_hash"] != _text(header_value, "previous_block_hash") or
            header["merkle_root"] != _text(header_value, "merkle_root") or
            header["time"] != _integer(header_value, "time") or
            header["block_hash"] != _text(details, "block_hash") or
            _integer(header_value, "height") != _integer(details, "block_height")):
        raise VerificationFailure("invalid_anchor_header", "Raw ScooterCoin header does not match the receipt.")

    branch = details["merkle_branch"]
    if not isinstance(branch, list) or len(branch) > 20:
        raise _malformed()
    siblings = [_hash_text(item) for item in branch]
    if not _verify_merkle(transaction_id, siblings, _integer(details, "merkle_index"), header["merkle_root"]):
        raise VerificationFailure("invalid_anchor_inclusion", "Regtest transaction Merkle inclusion is invalid.")

    batch_check = _verify_batch(details, proof["history"][receipt["sequence"]]["event_hash"]) if is_batch else {}
    return {
        "sequence": receipt["sequence"],
        "event_hash": receipt["event_hash"],
        "protocol_version": protocol,
        "commitment_matches": True,
        "inclusion_path_valid": True,
        "header_hash_valid": True,
        "previous_output_link_valid": "not_present",
        "depth_declared": {
            "confirmation_depth": depth,
            "required_confirmation_depth": required_depth,
        },
        **batch_check,
    }


def _parse_header(raw: bytes) -> dict[str, Any]:
    if len(raw) < 117:
        raise _malformed()
    signature_length, offset = _compact_size(raw, 116)
    if signature_length > 64 * 1024 or offset + signature_length != len(raw):
        raise _malformed()
    return {
        "version": struct.unpack("<i", raw[:4])[0],
        "previous_block_hash": raw[4:36][::-1].hex(),
        "merkle_root": raw[36:68][::-1].hex(),
        "time": struct.unpack("<I", raw[68:72])[0],
        "block_hash": _sha256d(raw[:80])[::-1].hex(),
    }


def _parse_transaction(raw: bytes) -> tuple[str, list[tuple[int, bytes]]]:
    reader = _Reader(raw)
    canonical = bytearray(reader.take(4))
    witness = reader.remaining >= 2 and raw[reader.offset] == 0 and raw[reader.offset + 1] != 0
    if witness:
        reader.take(2)
    input_count = reader.copy_varint(canonical)
    if not 1 <= input_count <= 1_000_000:
        raise _malformed()
    for _ in range(input_count):
        reader.copy(36, canonical)
        script_length = reader.copy_varint(canonical)
        if script_length > 16 * 1024 * 1024:
            raise _malformed()
        reader.copy(script_length + 4, canonical)
    output_count = reader.copy_varint(canonical)
    if not 1 <= output_count <= 1_000_000:
        raise _malformed()
    outputs: list[tuple[int, bytes]] = []
    for _ in range(output_count):
        value_bytes = reader.copy(8, canonical)
        value = struct.unpack("<q", value_bytes)[0]
        script_length = reader.copy_varint(canonical)
        if script_length > 16 * 1024 * 1024:
            raise _malformed()
        outputs.append((value, reader.copy(script_length, canonical)))
    if witness:
        for _ in range(input_count):
            items = reader.varint()
            if items > 1_000_000:
                raise _malformed()
            for _ in range(items):
                reader.take(reader.varint())
    reader.copy(4, canonical)
    if reader.remaining != 0:
        raise _malformed()
    return _sha256d(bytes(canonical))[::-1].hex(), outputs


class _Reader:
    def __init__(self, raw: bytes) -> None:
        self.raw = raw
        self.offset = 0

    @property
    def remaining(self) -> int:
        return len(self.raw) - self.offset

    def take(self, length: int) -> bytes:
        if length < 0 or length > self.remaining:
            raise _malformed()
        result = self.raw[self.offset:self.offset + length]
        self.offset += length
        return result

    def copy(self, length: int, destination: bytearray) -> bytes:
        result = self.take(length)
        destination.extend(result)
        return result

    def varint(self) -> int:
        value, self.offset = _compact_size(self.raw, self.offset)
        return value

    def copy_varint(self, destination: bytearray) -> int:
        start = self.offset
        value = self.varint()
        destination.extend(self.raw[start:self.offset])
        return value


def _compact_size(raw: bytes, offset: int) -> tuple[int, int]:
    if offset >= len(raw):
        raise _malformed()
    first = raw[offset]
    offset += 1
    if first < 253:
        return first, offset
    size = {253: 2, 254: 4, 255: 8}[first]
    if offset + size > len(raw):
        raise _malformed()
    value = int.from_bytes(raw[offset:offset + size], "little")
    if value < {253: 253, 254: 65_536, 255: 0x1_0000_0000}[first]:
        raise _malformed()
    return value, offset + size


def _pushdata(script: bytes) -> bytes | None:
    if len(script) < 2 or script[0] != 0x6a:
        return None
    offset = 1
    length = script[offset]
    offset += 1
    if length == 0x4c:
        if offset >= len(script):
            raise _malformed()
        length = script[offset]
        offset += 1
    elif length == 0x4d:
        if offset + 2 > len(script):
            raise _malformed()
        length = int.from_bytes(script[offset:offset + 2], "little")
        offset += 2
    elif length == 0x4e:
        return None
    if not 1 <= length <= 80 or offset + length != len(script):
        return None
    return script[offset:]


def _verify_merkle(txid: str, branch: list[str], index: int, expected_root: str) -> bool:
    if index < 0:
        return False
    current = bytes.fromhex(txid)[::-1]
    for level, sibling_text in enumerate(branch):
        sibling = bytes.fromhex(sibling_text)[::-1]
        if level == 0 and index % 2 != 0 and sibling == current:
            return False
        joined = current + sibling if index % 2 == 0 else sibling + current
        current = _sha256d(joined)
        index //= 2
    return index == 0 and current[::-1].hex() == expected_root


def _verify_batch(details: dict[str, Any], event_hash: str) -> dict[str, Any]:
    batch_id = canonical_uuid(_text(details, "batch_id"))
    root_text = _text(details, "batch_root")
    root = b64u_decode(root_text, "malformed_anchor_receipt")
    first = _integer(details, "first_register_sequence")
    last = _integer(details, "last_register_sequence")
    count = _integer(details, "batch_event_count")
    index = _integer(details, "batch_merkle_index")
    branch = details["batch_merkle_branch"]
    if (len(root) != 32 or first < 1 or last < first or not 1 <= count <= 10_000 or
            not 0 <= index < count or not isinstance(branch, list) or len(branch) > 14):
        raise _malformed()
    current = b64u_decode(event_hash, "malformed_anchor_receipt")
    for item in branch:
        if not isinstance(item, str):
            raise _malformed()
        sibling = b64u_decode(item, "malformed_anchor_receipt")
        if len(sibling) != 32:
            raise _malformed()
        current = _sha256d(current + sibling if index % 2 == 0 else sibling + current)
        index //= 2
    if index != 0 or current != root:
        raise VerificationFailure("invalid_anchor_inclusion", "SQL event batch Merkle inclusion is invalid.")
    return {"batch_id": batch_id, "batch_root": root_text, "batch_inclusion_path_valid": True}


def _text(value: dict[str, Any], name: str) -> str:
    if name not in value or not isinstance(value[name], str):
        raise _malformed()
    return value[name]


def _integer(value: dict[str, Any], name: str) -> int:
    if name not in value or not isinstance(value[name], JsonNumber):
        raise _malformed()
    token = value[name].token
    if not token.isascii() or not token.isdigit():
        raise _malformed()
    number = int(token)
    if number > 9_223_372_036_854_775_807:
        raise _malformed()
    return number


def _hash_text(value: Any) -> str:
    if not isinstance(value, str):
        raise _malformed()
    if _hash(value) is None:
        raise _malformed()
    return value


def _hash(value: str) -> bytes | None:
    if len(value) != 64 or any(character not in "0123456789abcdef" for character in value):
        return None
    return bytes.fromhex(value)


def _sha256d(value: bytes) -> bytes:
    return hashlib.sha256(hashlib.sha256(value).digest()).digest()


def _malformed() -> VerificationFailure:
    return VerificationFailure("malformed_anchor_receipt", "Malformed regtest anchor receipt.")
