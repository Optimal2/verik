# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Closed memory and PostgreSQL receipt consistency profiles."""

from __future__ import annotations

from typing import Any

from .errors import VerificationFailure
from .model import canonical_uuid, exact_fields
from .jsoncodec import safe_integer


def verify_memory(receipts: list[dict[str, Any]]) -> None:
    observed: list[tuple[int, int]] = []
    for receipt in receipts:
        if (receipt["protocol_version"] != "vdo-memory-register-v1" or
                receipt["role"] != "authoritative" or receipt["status"] != "final"):
            raise VerificationFailure("invalid_object", "Memory receipt is not final authoritative V1.")
        details = exact_fields(receipt["details"], ("register_sequence", "test_only"))
        register_sequence = safe_integer(details["register_sequence"], "invalid_object", positive=True)
        if details["test_only"] is not True:
            raise VerificationFailure("invalid_object", "Memory receipt must be explicitly test-only.")
        observed.append((receipt["sequence"], register_sequence))
    observed.sort()
    for previous, current in zip(observed, observed[1:]):
        if current[0] <= previous[0] or current[1] <= previous[1]:
            raise VerificationFailure("invalid_object", "Memory receipt sequences are not strictly increasing.")


def verify_postgresql(proof: dict[str, Any], receipts: list[dict[str, Any]]) -> None:
    register = proof["object"]["register"]
    for receipt in receipts:
        if (receipt["protocol_version"] != "vdo-sql-register-v1" or
                register["track"] != "postgresql" or
                register["protocol_version"] != "vdo-sql-register-v1" or
                receipt["network"] != register["network"] or
                receipt["role"] != "authoritative" or receipt["status"] != "final"):
            raise VerificationFailure("invalid_object", "PostgreSQL receipt does not match its closed profile.")
        canonical_uuid(receipt["network"], allow_nil=True)
        details = exact_fields(receipt["details"], ("isolation",))
        if details["isolation"] != "serializable":
            raise VerificationFailure("invalid_object", "PostgreSQL isolation declaration is not serializable.")
