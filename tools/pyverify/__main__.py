# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Command-line entry point: python -m pyverify PROOF --trust ARCHIVE."""

from __future__ import annotations

import json
import sys
from typing import Sequence

from .errors import EXIT_CODES, VerificationFailure
from .verifier import verify


def _arguments(argv: Sequence[str]) -> tuple[str, str, str | None, str | None, str | None, str]:
    if not argv or argv[0].startswith("--"):
        raise VerificationFailure("invalid_arguments")
    proof = argv[0]
    trust: str | None = None
    payload: str | None = None
    msp: str | None = None
    raw_header: str | None = None
    signature_policy = "allow-hybrid"
    signature_policy_seen = False
    index = 1
    while index < len(argv):
        flag = argv[index]
        if flag == "--json":
            index += 1
            continue
        if flag not in {"--trust", "--payload", "--msp", "--raw-header", "--signature-policy"} or index + 1 >= len(argv):
            raise VerificationFailure("invalid_arguments")
        destination = flag[2:].replace("-", "_")
        if (destination == "trust" and trust is not None or destination == "payload" and payload is not None or
                destination == "msp" and msp is not None or destination == "raw_header" and raw_header is not None):
            raise VerificationFailure("invalid_arguments")
        value = argv[index + 1]
        if not value.strip():
            raise VerificationFailure("invalid_arguments")
        if destination == "trust":
            trust = value
        elif destination == "payload":
            payload = value
        elif destination == "msp":
            msp = value
        elif destination == "raw_header":
            raw_header = value
        else:
            if signature_policy_seen or value not in {"allow-hybrid", "classical-only", "require-hybrid"}:
                raise VerificationFailure("invalid_arguments")
            signature_policy = value
            signature_policy_seen = True
        index += 2
    if not proof.strip() or trust is None:
        raise VerificationFailure("invalid_arguments")
    return proof, trust, payload, msp, raw_header, signature_policy


def main(argv: Sequence[str] | None = None) -> int:
    try:
        proof, trust, payload, msp, raw_header, signature_policy = _arguments(sys.argv[1:] if argv is None else argv)
        report = verify(
            proof, trust, payload_path=payload, msp_path=msp, raw_header_path=raw_header,
            signature_policy=signature_policy,
        )
        code = 0
    except VerificationFailure as exception:
        report = {"result": "INVALID", "error_code": exception.code, "detail": exception.detail}
        code = EXIT_CODES.get(exception.code, 70)
    except Exception:
        # Fail closed without leaking implementation details or a stack trace.
        report = {"result": "INVALID", "error_code": "internal", "detail": None}
        code = 70
    print(json.dumps(report, ensure_ascii=False, separators=(",", ":")))
    return code


if __name__ == "__main__":
    raise SystemExit(main())
