# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Stable, non-sensitive verification failures."""

from __future__ import annotations


class VerificationFailure(Exception):
    def __init__(self, code: str, detail: str | None = None):
        super().__init__(detail or code)
        self.code = code
        self.detail = detail


EXIT_CODES = {
    "invalid_arguments": 2,
    "input_unavailable": 3,
    "input_too_large": 4,
    "invalid_object": 10,
    "invalid_event": 11,
    "invalid_signature": 12,
    "not_final": 13,
    "unsupported_version": 14,
    "unsupported_algorithm": 15,
    "wrong_owner": 16,
    "revoked": 17,
    "stale_head": 18,
    "conflicting_transfer": 19,
    "payload_mismatch": 20,
    "invalid_anchor_commitment": 21,
    "receipt_event_mismatch": 22,
    "invalid_anchor_inclusion": 23,
    "invalid_anchor_header": 24,
    "malformed_anchor_receipt": 25,
    "policy_denied": 27,
    "internal": 70,
}
