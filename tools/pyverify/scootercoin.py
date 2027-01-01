# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Simulator-specific ScooterCoin commitments, headers, Merkle proofs, and lineage."""

from __future__ import annotations

from dataclasses import dataclass
import hashlib
import struct
from typing import Any

from .errors import VerificationFailure
from .jsoncodec import JsonNumber, b64u_decode, hash_bytes
from .model import canonical_uuid, exact_fields
from .scootercoin_regtest import verify_regtest_anchor


NETWORK = "scootercoin-simnet"
ANCHOR = "vdo-scootercoin-anchor-v1"
TRANSFER = "vdo-scootercoin-transfer-v1"
POSTGRESQL_BATCH = "vdo-postgresql-scootercoin-anchor-v1"
DETAIL_FIELDS = (
    "chain_id", "genesis_hash", "raw_transaction", "txid", "output_index", "block_header",
    "block_hash", "block_height", "merkle_branch", "merkle_index", "confirmation_depth",
    "required_confirmation_depth", "observed_tip_hash",
)
BATCH_DETAIL_FIELDS = (
    "batch_id", "batch_root", "first_register_sequence", "last_register_sequence",
    "batch_event_count", "batch_merkle_index", "batch_merkle_branch",
)
HEADER_FIELDS = ("version", "previous_block_hash", "merkle_root", "time", "height")
_ALLOWED_DETAILS = set(DETAIL_FIELDS)
_ALLOWED_BATCH_DETAILS = _ALLOWED_DETAILS | set(BATCH_DETAIL_FIELDS)


@dataclass(frozen=True)
class Input:
    txid: str
    output_index: int


@dataclass(frozen=True)
class Output:
    value: int
    script: str
    data: bytes


@dataclass(frozen=True)
class Transaction:
    inputs: tuple[Input, ...]
    outputs: tuple[Output, ...]


@dataclass(frozen=True)
class Header:
    version: int
    previous_hash: str
    merkle_root: str
    time: int
    height: int

    def encoded(self) -> bytes:
        return (struct.pack("<i", self.version) + bytes.fromhex(self.previous_hash) +
                bytes.fromhex(self.merkle_root) + struct.pack("<qq", self.time, self.height))

    @property
    def hash(self) -> str:
        return _double_sha256(self.encoded())


def verify_event_linkage(proof: dict[str, Any]) -> None:
    for receipt in proof["receipts"]:
        if receipt["track"] != "scootercoin":
            continue
        sequence = receipt["sequence"]
        if (receipt["object_id"] != proof["object"]["object_id"] or
                not 0 <= sequence < len(proof["history"]) or
                proof["history"][sequence]["object_id"] != receipt["object_id"] or
                proof["history"][sequence]["event_hash"] != receipt["event_hash"]):
            raise VerificationFailure("receipt_event_mismatch", "ScooterCoin receipt does not identify its event.")


def verify_scootercoin(proof: dict[str, Any], raw_header: bytes | None = None) -> list[dict[str, Any]]:
    verify_event_linkage(proof)
    receipts = [item for item in proof["receipts"] if item["track"] == "scootercoin"]
    regtest = [item for item in receipts if item["network"] == "regtest"]
    if regtest or raw_header is not None:
        if len(regtest) != 1 or len(regtest) != len(receipts):
            raise VerificationFailure(
                "invalid_arguments", "One regtest anchor and its separate raw header must be supplied together.",
            )
        return [verify_regtest_anchor(proof, regtest[0], raw_header)]
    batch_sequences = [
        item["sequence"] for item in proof["receipts"]
        if item["protocol_version"] == POSTGRESQL_BATCH
    ]
    if len(set(batch_sequences)) != len(batch_sequences):
        raise VerificationFailure("receipt_event_mismatch", "Duplicate SQL batch anchor receipt sequence.")
    verified: list[tuple[dict[str, Any], Transaction, dict[str, Any]]] = []
    for receipt in proof["receipts"]:
        if receipt["track"] == "scootercoin":
            verified.append(_verify_receipt(proof, receipt))
    transfers = [item for item in verified if item[0]["protocol_version"] == TRANSFER]
    sequences = [item[0]["sequence"] for item in transfers]
    if len(set(sequences)) != len(sequences):
        raise VerificationFailure("receipt_event_mismatch", "Duplicate transfer receipt sequence.")
    if len(transfers) > 1:
        if len(transfers) != len(proof["history"]) or sequences != list(range(len(proof["history"]))):
            raise VerificationFailure("receipt_event_mismatch", "Complete transfer receipt lineage has a gap or wrong order.")
    linked: dict[int, bool] = {}
    by_sequence = {item[0]["sequence"]: item for item in transfers}
    for receipt, transaction, _check in transfers:
        sequence = receipt["sequence"]
        if sequence == 0:
            linked[0] = True
            continue
        previous = by_sequence.get(sequence - 1)
        if previous is None:
            continue
        previous_txid = previous[0]["details"]["txid"]
        if not any(item.txid == previous_txid and item.output_index == 0 for item in transaction.inputs):
            raise VerificationFailure("invalid_anchor_commitment", "Transfer does not spend the previous object output.")
        linked[sequence] = True
    checks: list[dict[str, Any]] = []
    for receipt, _transaction, check in verified:
        is_transfer = receipt["protocol_version"] == TRANSFER
        check["previous_output_link_valid"] = linked.get(receipt["sequence"], "not_present") if is_transfer else "not_present"
        checks.append(check)
    return checks


def _verify_receipt(proof: dict[str, Any], receipt: dict[str, Any]) -> tuple[dict[str, Any], Transaction, dict[str, Any]]:
    protocol = receipt["protocol_version"]
    if protocol not in {ANCHOR, TRANSFER, POSTGRESQL_BATCH}:
        raise VerificationFailure("unsupported_version", "Unsupported ScooterCoin receipt protocol.")
    is_batch = protocol == POSTGRESQL_BATCH
    is_anchor = protocol == ANCHOR or is_batch
    if (receipt["network"] != NETWORK or receipt["role"] != ("anchor" if is_anchor else "authoritative") or
            (not is_anchor or is_batch) and receipt["status"] != "final"):
        raise _malformed()
    register = proof["object"]["register"]
    if not is_anchor and (register["track"] != "scootercoin" or register["protocol_version"] != TRANSFER or
                          register["network"] != NETWORK):
        raise VerificationFailure("receipt_event_mismatch", "Transfer receipt differs from the object register.")
    if is_batch and (register["track"] != "postgresql" or
                     register["protocol_version"] != "vdo-sql-register-v1"):
        raise VerificationFailure("receipt_event_mismatch", "SQL batch anchor requires a PostgreSQL object.")
    details = receipt["details"]
    allowed_details = _ALLOWED_BATCH_DETAILS if is_batch else _ALLOWED_DETAILS
    if not isinstance(details, dict) or any(name not in allowed_details for name in details):
        raise _malformed()
    if _text(details, "chain_id") != NETWORK or _hash_text(_text(details, "genesis_hash")) != _genesis_hash():
        raise _malformed()
    _hash_text(_text(details, "observed_tip_hash"))
    depth = _integer(details, "confirmation_depth", 2_147_483_647)
    required_depth = _integer(details, "required_confirmation_depth", 2_147_483_647)
    if (required_depth < 1 or receipt["status"] == "final" and depth < required_depth or
            receipt["status"] == "reorged" and depth != 0):
        raise _malformed()
    output_index = _integer(details, "output_index", 2_147_483_647)
    if output_index != (1 if is_anchor else 0):
        raise _malformed()
    raw = b64u_decode(_text(details, "raw_transaction"), "malformed_anchor_receipt")
    transaction = _parse_transaction(raw)
    txid = _hash_text(_text(details, "txid"))
    if txid != _double_sha256(raw):
        raise _malformed()
    event = proof["history"][receipt["sequence"]]
    _verify_commitment(proof, event, transaction, output_index, is_anchor, is_batch, details)
    batch_check = _verify_batch_inclusion(details, event) if is_batch else None

    header, block_hash, block_height = _read_header(details)
    header_valid: bool | str = "not_present"
    if header is not None:
        if header.height != block_height or header.hash != block_hash:
            raise VerificationFailure("invalid_anchor_header", "Block header hash or height does not match.")
        header_valid = True
    branch, transaction_index = _read_branch(details)
    if is_batch and (header is None or branch is None):
        raise VerificationFailure("invalid_anchor_inclusion", "SQL batch anchor requires block inclusion material.")
    inclusion_valid: bool | str = "not_present"
    if branch is not None:
        if header is None:
            raise _malformed()
        if not verify_merkle(txid, branch, transaction_index, header.merkle_root):
            raise VerificationFailure("invalid_anchor_inclusion", "Merkle branch does not prove transaction inclusion.")
        inclusion_valid = True
    check = {
        "sequence": receipt["sequence"],
        "event_hash": receipt["event_hash"],
        "protocol_version": protocol,
        "commitment_matches": True,
        "inclusion_path_valid": inclusion_valid,
        "header_hash_valid": header_valid,
        "previous_output_link_valid": "not_present",
        "depth_declared": {
            "confirmation_depth": depth,
            "required_confirmation_depth": required_depth,
        },
    }
    if batch_check is not None:
        check.update(batch_check)
    return receipt, transaction, check


def _verify_commitment(proof: dict[str, Any], event: dict[str, Any], transaction: Transaction,
                       output_index: int, is_anchor: bool, is_batch: bool,
                       details: dict[str, Any]) -> None:
    if output_index >= len(transaction.outputs):
        raise _malformed()
    output = transaction.outputs[output_index]
    if is_anchor:
        committed_hash = (hash_bytes(_text(details, "batch_root"), "malformed_anchor_receipt") if is_batch
                          else hash_bytes(event["event_hash"]))
        expected = ANCHOR.encode("ascii") + b"\0" + committed_hash
        if (sum(item.script == "OP_RETURN" for item in transaction.outputs) != 1 or
                output.script != "OP_RETURN" or output.data != expected):
            raise VerificationFailure(
                "invalid_anchor_commitment", "Anchor data output does not commit to the expected hash.",
            )
        return
    owner = event["recipient"]
    if owner is None:
        owner = proof["object"]["owner"]
        for earlier in proof["history"][:event["sequence"]]:
            if earlier["recipient"] is not None:
                owner = earlier["recipient"]
    object_marker = "simkey:vdo1_" + proof["object"]["object_id"].replace("-", "") + "_"
    expected_script = object_marker + event["event_hash"] + "_" + owner["key_id"][8:]
    if (output.value != 1 or output.script != expected_script or
            sum(item.script.startswith(object_marker) for item in transaction.outputs) != 1):
        raise VerificationFailure("invalid_anchor_commitment", "Object output does not match object, event, and recipient.")


def _verify_batch_inclusion(details: dict[str, Any], event: dict[str, Any]) -> dict[str, Any]:
    batch_id = canonical_uuid(_text(details, "batch_id"), "malformed_anchor_receipt")
    root_text = _text(details, "batch_root")
    root = hash_bytes(root_text, "malformed_anchor_receipt")
    first = _integer(details, "first_register_sequence", 9_223_372_036_854_775_807)
    last = _integer(details, "last_register_sequence", 9_223_372_036_854_775_807)
    count = _integer(details, "batch_event_count", 2_147_483_647)
    index = _integer(details, "batch_merkle_index", 2_147_483_647)
    branch_value = details.get("batch_merkle_branch")
    if (first < 1 or last < first or not 1 <= count <= 10_000 or not 0 <= index < count or
            not isinstance(branch_value, list) or len(branch_value) > 14):
        raise _malformed()
    branch: list[bytes] = []
    for item in branch_value:
        if not isinstance(item, str):
            raise _malformed()
        branch.append(hash_bytes(item, "malformed_anchor_receipt"))

    current = hash_bytes(event["event_hash"])
    remaining_index = index
    for sibling in branch:
        joined = current + sibling if remaining_index % 2 == 0 else sibling + current
        current = hashlib.sha256(hashlib.sha256(joined).digest()).digest()
        remaining_index //= 2
    if remaining_index != 0 or current != root:
        raise VerificationFailure(
            "invalid_anchor_inclusion", "Batch Merkle branch does not prove event inclusion.",
        )
    return {
        "batch_id": batch_id,
        "batch_root": root_text,
        "batch_inclusion_path_valid": True,
    }


def _read_header(details: dict[str, Any]) -> tuple[Header | None, str | None, int]:
    present = [details.get(name) is not None for name in ("block_header", "block_hash", "block_height")]
    if not any(present):
        return None, None, -1
    if not all(present) or not isinstance(details["block_header"], dict):
        raise _malformed()
    value = exact_fields(details["block_header"], HEADER_FIELDS, "malformed_anchor_receipt")
    version = _integer(value, "version", 2_147_483_647)
    previous = _hash_text(_text(value, "previous_block_hash"))
    root = _hash_text(_text(value, "merkle_root"))
    time = _integer(value, "time", 9_223_372_036_854_775_807)
    height = _integer(value, "height", 9_223_372_036_854_775_807)
    block_height = _integer(details, "block_height", 9_223_372_036_854_775_807)
    block_hash = _hash_text(_text(details, "block_hash"))
    if version < 1:
        raise _malformed()
    return Header(version, previous, root, time, height), block_hash, block_height


def _read_branch(details: dict[str, Any]) -> tuple[list[str] | None, int]:
    branch_value = details.get("merkle_branch")
    index_value = details.get("merkle_index")
    has_branch = branch_value is not None
    has_index = index_value is not None
    if not has_branch and not has_index:
        return None, -1
    if not isinstance(branch_value, list):
        raise _malformed()
    branch = [_hash_text(item) if isinstance(item, str) else (_ for _ in ()).throw(_malformed())
              for item in branch_value]
    if not has_index:
        if not branch:
            return None, -1
        raise _malformed()
    index = _integer(details, "merkle_index", 2_147_483_647)
    return branch, index


def verify_merkle(txid: str, branch: list[str], transaction_index: int, expected_root: str) -> bool:
    if transaction_index < 0 or len(branch) > 20:
        return False
    current = bytes.fromhex(txid)
    index = transaction_index
    if not branch:
        return index == 0 and current == bytes.fromhex(expected_root)
    for sibling_text in branch:
        sibling = bytes.fromhex(sibling_text)
        joined = current + sibling if index % 2 == 0 else sibling + current
        current = hashlib.sha256(hashlib.sha256(joined).digest()).digest()
        index //= 2
    return index == 0 and current == bytes.fromhex(expected_root)


def _parse_transaction(raw: bytes) -> Transaction:
    cursor = 0

    def take(length: int) -> bytes:
        nonlocal cursor
        if length < 0 or cursor + length > len(raw):
            raise _malformed()
        result = raw[cursor:cursor + length]
        cursor += length
        return result

    def int32() -> int:
        return struct.unpack("<i", take(4))[0]

    def int64() -> int:
        return struct.unpack("<q", take(8))[0]

    def byte_array() -> bytes:
        length = int32()
        if not 0 <= length <= 16 * 1024 * 1024:
            raise _malformed()
        return take(length)

    if int32() != 1:
        raise _malformed()
    input_count = int32()
    if not 0 <= input_count <= 1_000_000:
        raise _malformed()
    inputs: list[Input] = []
    unique: set[tuple[str, int]] = set()
    for _ in range(input_count):
        item = Input(take(32).hex(), int32())
        if item.output_index < 0 or (item.txid, item.output_index) in unique:
            raise _malformed()
        unique.add((item.txid, item.output_index))
        inputs.append(item)
    output_count = int32()
    if not 1 <= output_count <= 1_000_000:
        raise _malformed()
    outputs: list[Output] = []
    for _ in range(output_count):
        value = int64()
        script_bytes = byte_array()
        try:
            script = script_bytes.decode("utf-8", errors="strict")
        except UnicodeError as exception:
            raise _malformed() from exception
        data = byte_array()
        if script == "OP_RETURN":
            if value != 0:
                raise _malformed()
        else:
            suffix = script[7:] if script.startswith("simkey:") else ""
            if (not suffix or value <= 0 or data or
                    any(not (character.isascii() and (character.isalnum() or character in "-_"))
                        for character in suffix)):
                raise _malformed()
        outputs.append(Output(value, script, data))
    if cursor != len(raw):
        raise _malformed()
    return Transaction(tuple(inputs), tuple(outputs))


def _text(value: dict[str, Any], name: str) -> str:
    if name not in value or not isinstance(value[name], str):
        raise _malformed()
    return value[name]


def _integer(value: dict[str, Any], name: str, maximum: int) -> int:
    if name not in value or not isinstance(value[name], JsonNumber):
        raise _malformed()
    token = value[name].token
    if not token.isascii() or not token.isdigit():
        raise _malformed()
    try:
        number = int(token)
    except ValueError as exception:
        raise _malformed() from exception
    if number > maximum:
        raise _malformed()
    return number


def _hash_text(value: str) -> str:
    if len(value) != 64 or any(character not in "0123456789abcdef" for character in value):
        raise _malformed()
    return value


def _double_sha256(value: bytes) -> str:
    return hashlib.sha256(hashlib.sha256(value).digest()).hexdigest()


def _genesis_hash() -> str:
    script = b"simkey:genesis"
    transaction = (struct.pack("<iii", 1, 0, 1) + struct.pack("<q", 1_000_000) +
                   struct.pack("<i", len(script)) + script + struct.pack("<i", 0))
    txid = bytes.fromhex(_double_sha256(transaction))
    header = struct.pack("<i", 1) + bytes(32) + txid + struct.pack("<qq", 0, 0)
    return _double_sha256(header)


def _malformed() -> VerificationFailure:
    return VerificationFailure("malformed_anchor_receipt", "Malformed ScooterCoin receipt details.")
