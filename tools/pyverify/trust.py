# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Versioned local trust archives and event-time authorisation."""

from __future__ import annotations

from datetime import datetime
from typing import Any

from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.exceptions import InvalidSignature

from .errors import VerificationFailure
from .jsoncodec import JsonNumber, b64u_decode, key_id
from .model import (
    HYBRID_SUITE,
    SUITES,
    exact_fields,
    nullable_string,
    required_array,
    required_string,
    require_object,
    timestamp,
)


V1_FIELDS = (
    "key_id", "suite", "public_key", "role", "network", "valid_from", "valid_to", "successor",
)
V2_FIELDS = V1_FIELDS + ("compromised_from",)
ROLES = {"issuer", "owner", "register", "exporter"}


class TrustArchive:
    def __init__(self, value: Any):
        root = exact_fields(value, ("format", "version", "keys"))
        self.format = required_string(root, "format")
        if self.format not in {"vdo-trust-archive-v1", "vdo-trust-archive-v2"}:
            raise VerificationFailure("unsupported_version", "Unsupported trust archive format.")
        revision = root["version"]
        if not isinstance(revision, JsonNumber) or not revision.token.isascii() or not revision.token.isdigit():
            raise VerificationFailure("invalid_object", "Trust revision must be an integer.")
        self.version = int(revision.token)
        if not 1 <= self.version <= 2_147_483_647:
            raise VerificationFailure("invalid_object", "Trust revision must be a positive Int32.")
        self.keys: list[dict[str, Any]] = []
        self.by_id: dict[str, dict[str, Any]] = {}
        for item in required_array(root, "keys"):
            fields = V2_FIELDS if self.format.endswith("v2") else V1_FIELDS
            key = exact_fields(item, fields)
            for name in ("key_id", "suite", "public_key", "role", "network", "valid_from"):
                required_string(key, name)
            for name in ("valid_to", "successor") + (("compromised_from",) if fields is V2_FIELDS else ()):
                nullable_string(key, name)
            self._validate_key(key)
            if key["key_id"] in self.by_id:
                raise VerificationFailure("invalid_object", "Duplicate trusted key ID.")
            self.keys.append(key)
            self.by_id[key["key_id"]] = key
        if not 1 <= len(self.keys) <= 4096:
            raise VerificationFailure("invalid_object", "Trust key count is outside the limit.")
        for key in self.keys:
            successor_id = key["successor"]
            if successor_id is None:
                continue
            if successor_id not in self.by_id:
                raise VerificationFailure("invalid_object", "Successor is absent from the archive.")
            successor = self.by_id[successor_id]
            if (key["valid_to"] is None or successor["valid_from"] != key["valid_to"] or
                    successor["role"] != key["role"] or successor["network"] != key["network"] or
                    successor["key_id"] == key["key_id"]):
                raise VerificationFailure("invalid_object", "Successor continuity or role/network is invalid.")
            visited: set[str] = set()
            current = key
            while current["successor"] is not None:
                if current["key_id"] in visited:
                    raise VerificationFailure("invalid_object", "Successor chain contains a cycle.")
                visited.add(current["key_id"])
                current = self.by_id[current["successor"]]

    def _validate_key(self, key: dict[str, Any]) -> None:
        if key["role"] not in ROLES or not key["network"].strip():
            raise VerificationFailure("invalid_object", "Trust role or network is invalid.")
        valid_from = timestamp(key["valid_from"])
        valid_to = timestamp(key["valid_to"]) if key["valid_to"] is not None else None
        if valid_to is not None and valid_to <= valid_from:
            raise VerificationFailure("invalid_object", "Trust valid_to must follow valid_from.")
        if key.get("compromised_from") is not None:
            timestamp(key["compromised_from"])
        if key["successor"] is not None and not key["successor"].strip():
            raise VerificationFailure("invalid_object", "Successor key ID is blank.")
        if key["suite"] not in SUITES:
            raise VerificationFailure("unsupported_algorithm", "Unknown trusted-key suite.")
        public = b64u_decode(key["public_key"])
        expected_length = 32 if key["suite"] == "ed25519" else 1344 if key["suite"] == HYBRID_SUITE else 65
        if len(public) != expected_length or key["key_id"] != key_id(public):
            raise VerificationFailure("invalid_object", "Trusted key bytes, length, and ID do not match.")
        if key["suite"] == "ecdsa-secp256r1-sha256":
            try:
                ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), public)
            except (ValueError, InvalidSignature) as exception:
                raise VerificationFailure("invalid_object", "Trusted P-256 public point is invalid.") from exception

    def resolve_reference(self, reference: dict[str, str], role: str, network: str,
                          policy_time: datetime) -> dict[str, Any]:
        key = self.by_id.get(reference["key_id"])
        if (key is None or key["suite"] != reference["suite"] or
                key["public_key"] != reference["public_key"]):
            raise VerificationFailure("invalid_signature", "The exact key is absent from the trust archive.")
        self._authorize(key, role, network, policy_time)
        return key

    def resolve_signature(self, signature: dict[str, str], role: str | None, network: str,
                          policy_time: datetime) -> dict[str, Any]:
        key = self.by_id.get(signature["key_id"])
        if key is None or key["suite"] != signature["suite"]:
            raise VerificationFailure("invalid_signature", "Signature does not resolve to an exact trusted key.")
        if role is not None:
            self._authorize(key, role, network, policy_time)
        else:
            self._check_network_time(key, network, policy_time)
        return key

    def _authorize(self, key: dict[str, Any], role: str, network: str, policy_time: datetime) -> None:
        if key["role"] != role:
            raise VerificationFailure("invalid_signature", "Trusted key has the wrong role.")
        self._check_network_time(key, network, policy_time)

    @staticmethod
    def _check_network_time(key: dict[str, Any], network: str, policy_time: datetime) -> None:
        network_matches = key["network"] == network or (key["network"] == "*" and key["role"] != "register")
        valid_from = timestamp(key["valid_from"])
        valid_to = timestamp(key["valid_to"]) if key["valid_to"] is not None else None
        compromised = timestamp(key["compromised_from"]) if key.get("compromised_from") is not None else None
        if (not network_matches or policy_time < valid_from or
                valid_to is not None and policy_time >= valid_to or
                compromised is not None and policy_time >= compromised):
            raise VerificationFailure("invalid_signature", "Key is outside its network or event-time trust policy.")

    def is_authorized_issuer_successor(self, obj: dict[str, Any], event: dict[str, Any]) -> bool:
        if event["operation"] != "revoke" or event["actor"] == obj["issuer"]:
            return False
        try:
            actor = event["actor"]
            self.resolve_reference(actor, "issuer", obj["register"]["network"], timestamp(event["occurred_at"]))
            current = self.by_id.get(obj["issuer"]["key_id"])
            if (current is None or current["suite"] != obj["issuer"]["suite"] or
                    current["public_key"] != obj["issuer"]["public_key"] or current["role"] != "issuer"):
                return False
            visited: set[str] = set()
            while current["successor"] is not None and current["key_id"] not in visited:
                visited.add(current["key_id"])
                current = self.by_id[current["successor"]]
                if current["key_id"] == actor["key_id"]:
                    return True
        except (VerificationFailure, KeyError):
            return False
        return False

    def contains_exact_key(self, reference: dict[str, str]) -> bool:
        key = self.by_id.get(reference["key_id"])
        return (key is not None and key["suite"] == reference["suite"] and
                key["public_key"] == reference["public_key"])
