# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

from __future__ import annotations

import json
from pathlib import Path
import sys

import pytest


TOOLS = Path(__file__).resolve().parents[2]
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))

from pyverify import EXIT_CODES, verify  # noqa: E402
from pyverify.__main__ import main  # noqa: E402


REPO = TOOLS.parent
OFFLINE = REPO / "test-vectors" / "offline"


def case(proof: str, trust: str, error: str | None = None, *, msp: str | None = None,
         payload: str | None = None) -> tuple[str, str, str | None, str | None, str | None]:
    return proof, trust, error, msp, payload


ROOT_TRUST = "trust-archive.json"
PG_TRUST = "postgresql/trust-archive.json"
PG_ANCHORED_TRUST = "postgresql-anchored/trust-archive.json"
SC_TRUST = "scootercoin/trust-archive.json"
FABRIC_TRUST = "fabric/trust-archive.json"
FABRIC_MSP = "fabric/msp-archive.json"
ROTATION_TRUST = "rotation/trust-archive-v2.json"
HYBRID_TRUST = "hybrid/trust-archive.json"

CASES = [
    case("active.vdo-proof.json", ROOT_TRUST),
    case("revoked.vdo-proof.json", ROOT_TRUST),
    case("tampered-claim.vdo-proof.json", ROOT_TRUST, "invalid_event"),
    case("tampered-recipient.vdo-proof.json", ROOT_TRUST, "invalid_event"),
    case("tampered-event-hash.vdo-proof.json", ROOT_TRUST, "invalid_event"),
    case("tampered-receipt-detail.vdo-proof.json", ROOT_TRUST, "invalid_object"),
    case("tampered-proof-signature.vdo-proof.json", ROOT_TRUST, "invalid_signature"),
    case("invalid-receipt-profile-resigned.vdo-proof.json", ROOT_TRUST, "invalid_object"),
    case("newer-version.vdo-proof.json", ROOT_TRUST, "unsupported_version"),
    case("active.vdo-proof.json", "unknown-anchor-trust-archive.json", "invalid_signature"),
    case("active.vdo-proof.json", ROOT_TRUST, payload="payload.bin"),
    case("active.vdo-proof.json", ROOT_TRUST, "payload_mismatch", payload="other-payload.bin"),
    case("revoked.vdo-proof.json", ROOT_TRUST, "payload_mismatch", payload="payload.bin"),

    case("postgresql/postgresql.vdo-proof.json", PG_TRUST),
    case("postgresql/tampered-track.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-network.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-protocol-version.vdo-proof.json", PG_TRUST, "unsupported_version"),
    case("postgresql/tampered-object-id.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-event-hash.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-sequence.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-role.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-status.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-observed-at.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-details.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-receipt-hash.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/tampered-receipt-signature.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/incomplete-receipt.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/invalid-details-resigned.vdo-proof.json", PG_TRUST, "invalid_object"),
    case("postgresql/foreign-track.vdo-proof.json", PG_TRUST, "malformed_anchor_receipt"),

    case("postgresql-anchored/postgresql-anchored.vdo-proof.json", PG_ANCHORED_TRUST),
    case("postgresql-anchored/tampered-batch-branch-resigned.vdo-proof.json",
         PG_ANCHORED_TRUST, "invalid_anchor_inclusion"),
    case("postgresql-anchored/tampered-batch-root-resigned.vdo-proof.json",
         PG_ANCHORED_TRUST, "invalid_anchor_commitment"),
    case("postgresql-anchored/tampered-batch-txid-resigned.vdo-proof.json",
         PG_ANCHORED_TRUST, "malformed_anchor_receipt"),

    case("scootercoin/scootercoin.vdo-proof.json", SC_TRUST),
    case("scootercoin/legacy-head-only.vdo-proof.json", SC_TRUST),
    case("scootercoin/anchor.vdo-proof.json", SC_TRUST),
    case("scootercoin/without-inclusion.vdo-proof.json", SC_TRUST),
    case("scootercoin/invalid-commitment-resigned.vdo-proof.json", SC_TRUST, "invalid_anchor_commitment"),
    case("scootercoin/broken-transfer-lineage-resigned.vdo-proof.json", SC_TRUST, "invalid_anchor_commitment"),
    case("scootercoin/wrong-event-linkage-resigned.vdo-proof.json", SC_TRUST, "receipt_event_mismatch"),
    case("scootercoin/missing-middle-receipt-resigned.vdo-proof.json", SC_TRUST, "receipt_event_mismatch"),
    case("scootercoin/reordered-receipts-resigned.vdo-proof.json", SC_TRUST, "receipt_event_mismatch"),
    case("scootercoin/duplicate-receipt-resigned.vdo-proof.json", SC_TRUST, "receipt_event_mismatch"),
    case("scootercoin/foreign-object-receipt-resigned.vdo-proof.json", SC_TRUST, "receipt_event_mismatch"),
    case("scootercoin/broken-inclusion-resigned.vdo-proof.json", SC_TRUST, "invalid_anchor_inclusion"),
    case("scootercoin/invalid-header-resigned.vdo-proof.json", SC_TRUST, "invalid_anchor_header"),
    case("scootercoin/invalid-depth-resigned.vdo-proof.json", SC_TRUST, "malformed_anchor_receipt"),
    case("scootercoin/malformed-receipt-resigned.vdo-proof.json", SC_TRUST, "malformed_anchor_receipt"),
    case("scootercoin/future-profile.vdo-proof.json", SC_TRUST, "unsupported_version"),

    case("fabric/fabric.vdo-proof.json", FABRIC_TRUST, msp=FABRIC_MSP),
    case("fabric/tampered-event.vdo-proof.json", FABRIC_TRUST, "invalid_event", msp=FABRIC_MSP),
    case("fabric/tampered-receipt.vdo-proof.json", FABRIC_TRUST, "invalid_object", msp=FABRIC_MSP),
    case("fabric/insufficient-endorsement.vdo-proof.json", FABRIC_TRUST, "policy_denied", msp=FABRIC_MSP),
    case("fabric/fabric.vdo-proof.json", FABRIC_TRUST, "invalid_signature", msp="fabric/wrong-msp-archive.json"),

    case("rotation/rotated-history.vdo-proof.json", ROTATION_TRUST),
    case("rotation/rotated-history-legacy-exporter.vdo-proof.json", ROTATION_TRUST),
    case("rotation/outside-validity-exporter.vdo-proof.json", ROTATION_TRUST, "invalid_signature"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/compromised-owner-trust-archive-v2.json", "invalid_signature"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/compromised-register-trust-archive-v2.json", "invalid_signature"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/compromised-issuer-trust-archive-v2.json", "invalid_signature"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/missing-owner-trust-archive-v2.json", "invalid_signature"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/missing-issuer-trust-archive-v2.json", "invalid_signature"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/wrong-role-trust-archive-v2.json", "invalid_signature"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/gap-trust-archive-v2.json", "invalid_signature"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/duplicate-key-trust-archive-v2.json", "invalid_object"),
    case("rotation/rotated-history.vdo-proof.json", "rotation/tampered-trust-archive-v2.json", "invalid_object"),

    case("adversarial/oversized-string.vdo-proof.json", ROOT_TRUST, "invalid_object"),
    case("adversarial/oversized-array.vdo-proof.json", ROOT_TRUST, "invalid_object"),
    case("adversarial/oversized-nesting.vdo-proof.json", ROOT_TRUST, "invalid_object"),
    case("adversarial/nil-proof-id.vdo-proof.json", ROOT_TRUST, "invalid_object"),
    case("adversarial/ed25519-identity-issuer.vdo-proof.json",
         "adversarial/ed25519-identity-issuer-trust-archive.json", "invalid_signature"),
    case("adversarial/ed25519-noncanonical-issuer.vdo-proof.json",
         "adversarial/ed25519-noncanonical-issuer-trust-archive.json", "invalid_signature"),
    case("adversarial/untrusted-issuer-and-tampered-receipt.vdo-proof.json",
         "adversarial/untrusted-issuer-trust-archive.json", "invalid_object"),
    case("adversarial/non-string-proof-format.vdo-proof.json", ROOT_TRUST, "invalid_object"),
    case("adversarial/non-string-object-format.vdo-proof.json", ROOT_TRUST, "invalid_object"),
    case("active.vdo-proof.json", "adversarial/off-curve-p256-trust-archive.json", "invalid_object"),
    case("active.vdo-proof.json", "adversarial/lone-surrogate-trust-archive.json", "invalid_object"),

    case("hybrid/hybrid.vdo-proof.json", HYBRID_TRUST, payload="hybrid/payload.bin"),
]


@pytest.mark.parametrize(("proof", "trust", "expected_error", "msp", "payload"), CASES,
                         ids=[f"{index:02d}-{item[0]}" for index, item in enumerate(CASES)])
def test_committed_vector_matches_recorded_csharp_outcome(
        proof: str, trust: str, expected_error: str | None, msp: str | None, payload: str | None) -> None:
    if expected_error is None:
        report = verify(OFFLINE / proof, OFFLINE / trust,
                        payload_path=OFFLINE / payload if payload else None,
                        msp_path=OFFLINE / msp if msp else None)
        assert report["result"] == "VALID_AS_EXPORTED"
        assert report["error_code"] is None
        assert report["current_register_state_checked"] is False
        return
    with pytest.raises(Exception) as caught:
        verify(OFFLINE / proof, OFFLINE / trust,
               payload_path=OFFLINE / payload if payload else None,
               msp_path=OFFLINE / msp if msp else None)
    assert type(caught.value).__name__ == "VerificationFailure"
    assert caught.value.code == expected_error
    assert EXIT_CODES[caught.value.code] != 0


def test_every_offline_file_and_every_proof_vector_is_covered() -> None:
    proofs = {item.relative_to(OFFLINE).as_posix() for item in OFFLINE.rglob("*.vdo-proof.json")}
    all_files = {item.relative_to(OFFLINE).as_posix() for item in OFFLINE.rglob("*") if item.is_file()}
    assert len(proofs) == 62
    used: set[str] = set()
    for proof, trust, _error, msp, payload in CASES:
        used.update(item for item in (proof, trust, msp, payload) if item is not None)
    assert proofs <= used
    assert used == all_files, f"uncovered={sorted(all_files - used)}, unknown={sorted(used - all_files)}"


def test_module_entry_point_prints_matching_result_and_error_code(capsys: pytest.CaptureFixture[str]) -> None:
    assert main([str(OFFLINE / "active.vdo-proof.json"), "--trust", str(OFFLINE / ROOT_TRUST)]) == 0
    success = json.loads(capsys.readouterr().out)
    assert success["result"] == "VALID_AS_EXPORTED"
    assert success["error_code"] is None
    assert main([str(OFFLINE / "tampered-claim.vdo-proof.json"), "--trust", str(OFFLINE / ROOT_TRUST)]) == 11
    failure = json.loads(capsys.readouterr().out)
    assert failure["result"] == "INVALID"
    assert failure["error_code"] == "invalid_event"
