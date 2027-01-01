# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Fabric receipt, exact MSP-anchor, endorsement, and commit-attestation checks."""

from __future__ import annotations

from datetime import datetime
import base64
import hashlib
from typing import Any

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.x509 import load_pem_x509_certificate

from .errors import VerificationFailure
from .jsoncodec import b64u_decode
from .model import required_array, required_string, require_object, timestamp
from . import protobuf as wire


class MspArchive:
    def __init__(self, value: Any):
        root = require_object(value)
        if root.get("format") != "vdo-fabric-msp-trust-v1":
            raise VerificationFailure("unsupported_version", "Unsupported Fabric MSP archive.")
        for name in ("channel_id", "genesis_hash", "chaincode_name", "chaincode_version", "package_id"):
            value_text = required_string(root, name)
            if not value_text.strip():
                raise VerificationFailure("invalid_object", "Blank Fabric MSP field.")
        self.value = root
        self.network = root["channel_id"] + ":" + root["genesis_hash"]
        self.required_endorsers = _string_array(root, "required_endorsing_organizations")
        self.required_committers = _string_array(root, "required_committing_organizations")
        self.anchors = required_array(root, "anchors")
        if not self.required_endorsers or not self.required_committers or not self.anchors:
            raise VerificationFailure("invalid_object", "Fabric policies and anchors must be non-empty.")
        for anchor in self.anchors:
            item = require_object(anchor)
            required_string(item, "msp_id")
            required_string(item, "certificate_pem")
            timestamp(required_string(item, "not_before"))
            timestamp(required_string(item, "not_after"))

    def certificate(self, msp_id: str, pem: str, observed_at: datetime):
        matches = [item for item in self.anchors if item.get("msp_id") == msp_id and
                   item.get("certificate_pem") == pem]
        if len(matches) != 1:
            raise VerificationFailure("invalid_object", "Fabric identity is not an exact unique trusted anchor.")
        anchor = matches[0]
        if not timestamp(anchor["not_before"]) <= observed_at <= timestamp(anchor["not_after"]):
            raise VerificationFailure("invalid_object", "MSP anchor is outside its validity interval.")
        try:
            certificate = load_pem_x509_certificate(pem.encode("utf-8"))
            return certificate.public_key()
        except (ValueError, UnicodeError):
            # The deterministic legacy certificates encode a DER NULL in the inner signature
            # algorithm. The exact certificate is still anchor-bound; only its SPKI is needed.
            try:
                return _public_key_from_legacy_pem(pem)
            except (ValueError, UnicodeError, IndexError) as exception:
                raise VerificationFailure("invalid_object", "MSP certificate or SPKI is invalid.") from exception


def _string_array(root: dict[str, Any], name: str) -> list[str]:
    values = required_array(root, name)
    if any(not isinstance(item, str) for item in values):
        raise VerificationFailure("invalid_object", "Fabric organisation array must contain strings.")
    return values


def verify_fabric(proof: dict[str, Any], archive: MspArchive) -> None:
    for receipt in proof["receipts"]:
        if receipt["track"] != "fabric":
            continue
        if receipt["protocol_version"] != "vdo-fabric-chaincode-v1":
            raise VerificationFailure("unsupported_version", "Unsupported Fabric receipt protocol.")
        if proof["object"]["register"]["network"] != archive.network or receipt["network"] != archive.network:
            raise VerificationFailure("invalid_signature", "Fabric object or receipt network differs from MSP trust.")
        details = receipt["details"]
        declared_endorsers = _optional_strings(details, "endorsing_organizations")
        declared_committers = _optional_strings(details, "committing_organizations")
        if (declared_endorsers is not None and any(item not in declared_endorsers for item in archive.required_endorsers) or
                declared_committers is not None and any(item not in declared_committers for item in archive.required_committers)):
            raise VerificationFailure("policy_denied", "Declared Fabric organisations do not satisfy policy.")
        _verify_receipt(receipt, archive)


def _optional_strings(details: Any, name: str) -> list[str] | None:
    if not isinstance(details, dict) or not isinstance(details.get(name), list):
        return None
    values = details[name]
    return values if all(isinstance(item, str) for item in values) else None


def _verify_receipt(receipt: dict[str, Any], archive: MspArchive) -> None:
    try:
        if (receipt["role"] != "authoritative" or receipt["status"] != "final" or
                receipt["network"] != archive.network):
            raise wire.WireError("Fabric receipt role, finality, or network is invalid.")
        details = receipt["details"]
        allowed = {
            "channel_id", "genesis_hash", "chaincode_name", "chaincode_version", "package_id", "txid",
            "block_number", "block_hash", "validation_code", "endorsing_organizations",
            "committing_organizations", "prepared_transaction", "block",
        }
        if not isinstance(details, dict) or any(name not in allowed for name in details):
            raise wire.WireError("Unknown Fabric receipt detail.")
        for name in ("channel_id", "genesis_hash", "chaincode_name", "chaincode_version", "package_id"):
            if details.get(name) != archive.value[name]:
                raise wire.WireError("Fabric receipt does not match MSP archive.")
        if details.get("validation_code") != "VALID":
            raise wire.WireError("Fabric receipt is not VALID.")
        declared_endorsers = details.get("endorsing_organizations")
        declared_committers = details.get("committing_organizations")
        if (not isinstance(declared_endorsers, list) or not isinstance(declared_committers, list) or
                any(not isinstance(item, str) for item in declared_endorsers + declared_committers)):
            raise wire.WireError("Declared Fabric organisation arrays are invalid.")
        block_number = details.get("block_number")
        if not hasattr(block_number, "token") or not block_number.token.isascii() or not block_number.token.isdigit():
            raise wire.WireError("Fabric block number is not an unsigned integer.")
        number = int(block_number.token)
        if number > 18_446_744_073_709_551_615:
            raise wire.WireError("Fabric block number exceeds UInt64.")
        transaction_id = required_string(details, "txid")
        expected_block_hash = required_string(details, "block_hash")
        envelope_bytes = b64u_decode(required_string(details, "prepared_transaction"))
        block_bytes = b64u_decode(required_string(details, "block"))
        envelope = wire.parse(envelope_bytes)
        block = wire.parse(block_bytes)
        header_bytes = wire.bytes_field(block, 1)
        header = wire.parse(header_bytes)
        if wire.uint_field(header, 1) != number or _block_hash(header) != expected_block_hash:
            raise wire.WireError("Fabric block number or hash is invalid.")
        data = wire.parse(wire.bytes_field(block, 2))
        transactions = wire.all_bytes(data, 1)
        matches = [index for index, item in enumerate(transactions) if item == envelope_bytes]
        metadata_items = wire.all_bytes(wire.parse(wire.bytes_field(block, 3)), 1)
        if len(matches) != 1 or len(metadata_items) <= 2:
            raise wire.WireError("Fabric transaction is not unique or validation metadata is absent.")
        transaction_index = matches[0]
        validation = metadata_items[2]
        if transaction_index >= len(validation) or validation[transaction_index] != 0:
            raise wire.WireError("Fabric transaction validation code is not VALID.")

        payload = wire.parse(wire.bytes_field(envelope, 1))
        payload_header = wire.parse(wire.bytes_field(payload, 1))
        channel_header = wire.parse(wire.bytes_field(payload_header, 1))
        extension = wire.parse(wire.bytes_field(channel_header, 7))
        chaincode_id = wire.parse(wire.bytes_field(extension, 2))
        if (wire.text_field(channel_header, 4) != archive.value["channel_id"] or
                wire.text_field(channel_header, 5) != transaction_id or
                wire.text_field(chaincode_id, 1) != archive.value["chaincode_name"]):
            raise wire.WireError("Fabric channel, transaction, or chaincode binding is invalid.")

        observed_at = timestamp(receipt["observed_at"])
        endorsers = _verify_endorsements(payload, archive, observed_at)
        committers = _verify_committers(metadata_items[0], header_bytes, archive, observed_at)
        if (sorted(endorsers) != sorted(declared_endorsers) or
                sorted(committers) != sorted(declared_committers) or
                any(item not in endorsers for item in archive.required_endorsers) or
                any(item not in committers for item in archive.required_committers)):
            raise wire.WireError("Actual Fabric attestations do not match declarations and policy.")
    except VerificationFailure as exception:
        if exception.code in {"policy_denied", "unsupported_version"}:
            raise
        raise VerificationFailure("invalid_object", "Fabric receipt or attestation is invalid.") from exception
    except (wire.WireError, KeyError, IndexError, ValueError, TypeError, OverflowError) as exception:
        raise VerificationFailure("invalid_object", "Fabric receipt or attestation is invalid.") from exception


def _verify_endorsements(payload: wire.Message, archive: MspArchive, observed_at: datetime) -> set[str]:
    transaction = wire.parse(wire.bytes_field(payload, 2))
    organisations: set[str] = set()
    for action_bytes in wire.all_bytes(transaction, 2):
        action = wire.parse(action_bytes)
        action_payload = wire.parse(wire.bytes_field(action, 2))
        endorsed_action = wire.parse(wire.bytes_field(action_payload, 2))
        response = wire.bytes_field(endorsed_action, 2)
        for endorsement_bytes in wire.all_bytes(endorsed_action, 3):
            endorsement = wire.parse(endorsement_bytes)
            identity_bytes = wire.bytes_field(endorsement, 1)
            identity = wire.parse(identity_bytes)
            msp_id = wire.text_field(identity, 1)
            pem = wire.text_field(identity, 2)
            certificate = archive.certificate(msp_id, pem, observed_at)
            _verify_ecdsa(certificate, response + identity_bytes, wire.bytes_field(endorsement, 2))
            organisations.add(msp_id)
    return organisations


def _verify_committers(metadata_bytes: bytes, header_bytes: bytes, archive: MspArchive,
                       observed_at: datetime) -> set[str]:
    metadata = wire.parse(metadata_bytes)
    value = wire.bytes_field(metadata, 1) if 1 in metadata else b""
    organisations: set[str] = set()
    for signature_bytes in wire.all_bytes(metadata, 2):
        signature = wire.parse(signature_bytes)
        signature_header = wire.bytes_field(signature, 1)
        creator = wire.bytes_field(wire.parse(signature_header), 1)
        identity = wire.parse(creator)
        msp_id = wire.text_field(identity, 1)
        pem = wire.text_field(identity, 2)
        certificate = archive.certificate(msp_id, pem, observed_at)
        _verify_ecdsa(certificate, value + signature_header + header_bytes, wire.bytes_field(signature, 2))
        organisations.add(msp_id)
    return organisations


def _verify_ecdsa(public: Any, message: bytes, signature: bytes) -> None:
    try:
        if not isinstance(public, ec.EllipticCurvePublicKey):
            raise InvalidSignature("Not an ECDSA certificate.")
        public.verify(signature, message, ec.ECDSA(hashes.SHA256()))
    except (InvalidSignature, ValueError, TypeError) as exception:
        raise wire.WireError("Fabric ECDSA attestation is invalid.") from exception


def _block_hash(header: wire.Message) -> str:
    encoded = _der_sequence(
        _der_integer(wire.uint_field(header, 1)),
        _der_octets(wire.bytes_field(header, 2)),
        _der_octets(wire.bytes_field(header, 3)),
    )
    return hashlib.sha256(encoded).hexdigest()


def _der_sequence(*items: bytes) -> bytes:
    content = b"".join(items)
    return b"\x30" + _der_length(len(content)) + content


def _der_integer(value: int) -> bytes:
    content = value.to_bytes(max(1, (value.bit_length() + 7) // 8), "big")
    if content[0] & 0x80:
        content = b"\0" + content
    return b"\x02" + _der_length(len(content)) + content


def _der_octets(value: bytes) -> bytes:
    return b"\x04" + _der_length(len(value)) + value


def _der_length(length: int) -> bytes:
    if length < 128:
        return bytes([length])
    encoded = length.to_bytes((length.bit_length() + 7) // 8, "big")
    return bytes([0x80 | len(encoded)]) + encoded


def _public_key_from_legacy_pem(pem: str) -> ec.EllipticCurvePublicKey:
    """Read a P-256 SPKI from an exact-anchor certificate with a legacy inner NULL."""

    lines = [line.strip() for line in pem.splitlines() if line and not line.startswith("-----")]
    der = base64.b64decode("".join(lines), validate=True)
    certificate = _der_tlv(der, 0)[1]
    tbs = _der_tlv(certificate, 0)[1]
    children = _der_children(tbs)
    index = 1 if children and children[0][0] == 0xA0 else 0
    # serialNumber, signature, issuer, validity, subject precede subjectPublicKeyInfo.
    spki = children[index + 5][2]
    spki_children = _der_children(spki)
    algorithm = spki_children[0][2]
    subject_key = spki_children[1]
    if subject_key[0] != 3 or not subject_key[2] or subject_key[2][0] != 0:
        raise ValueError("Invalid subject public key bit string.")
    # id-ecPublicKey = 1.2.840.10045.2.1; secp256r1 = 1.2.840.10045.3.1.7.
    if (b"\x2a\x86\x48\xce\x3d\x02\x01" not in algorithm or
            b"\x2a\x86\x48\xce\x3d\x03\x01\x07" not in algorithm):
        raise ValueError("Legacy SPKI is not P-256.")
    return ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), subject_key[2][1:])


def _der_children(sequence: bytes) -> list[tuple[int, bytes, bytes]]:
    result: list[tuple[int, bytes, bytes]] = []
    offset = 0
    while offset < len(sequence):
        tag, content, offset = _der_tlv(sequence, offset)
        result.append((tag, content, content))
    return result


def _der_tlv(data: bytes, offset: int) -> tuple[int, bytes, int]:
    if offset >= len(data):
        raise ValueError("Missing DER tag.")
    tag = data[offset]
    offset += 1
    if offset >= len(data):
        raise ValueError("Missing DER length.")
    first = data[offset]
    offset += 1
    if first < 128:
        length = first
    else:
        count = first & 0x7F
        if count == 0 or count > 4 or offset + count > len(data):
            raise ValueError("Invalid DER length.")
        if data[offset] == 0:
            raise ValueError("Non-minimal DER length.")
        length = int.from_bytes(data[offset:offset + count], "big")
        offset += count
        if length < 128:
            raise ValueError("Non-minimal DER long length.")
    end = offset + length
    if end > len(data):
        raise ValueError("Truncated DER value.")
    return tag, data[offset:end], end
