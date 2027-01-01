# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Independent, offline VDO proof verifier implemented from docs/en/spec/vdo-proof-v1.md."""

from .errors import EXIT_CODES, VerificationFailure
from .verifier import verify

__all__ = ["EXIT_CODES", "VerificationFailure", "verify"]
