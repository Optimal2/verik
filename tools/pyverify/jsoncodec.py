# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Strict JSON input and RFC 8785 canonicalisation for the proof specification."""

from __future__ import annotations

from dataclasses import dataclass
import base64
import binascii
import hashlib
import json
import math
import re
from typing import Any

from .errors import VerificationFailure


_SAFE_INTEGER = 9_007_199_254_740_991
_INTEGER_TOKEN = re.compile(r"0|[1-9][0-9]*\Z")
_B64URL = re.compile(r"[A-Za-z0-9_-]+\Z")
_ESCAPES = {
    '"': '\\"',
    "\\": "\\\\",
    "\b": "\\b",
    "\t": "\\t",
    "\n": "\\n",
    "\f": "\\f",
    "\r": "\\r",
}


@dataclass(frozen=True)
class JsonNumber:
    """A JSON number together with its original token for protocol-integer checks."""

    token: str

    def binary64(self) -> float:
        try:
            value = float(self.token)
        except (ValueError, OverflowError) as exception:
            raise VerificationFailure("invalid_object", "Invalid JSON number.") from exception
        if not math.isfinite(value):
            raise VerificationFailure("invalid_object", "JSON number is outside finite binary64 range.")
        return value


def parse_json(data: bytes, *, maximum_depth: int, string_limit: int | None = 65_536,
               array_limit: int | None = 10_000) -> Any:
    if not data:
        raise VerificationFailure("invalid_object", "JSON input is empty.")
    if data.startswith(b"\xef\xbb\xbf"):
        raise VerificationFailure("invalid_object", "UTF-8 BOM is not allowed.")
    try:
        text = data.decode("utf-8", errors="strict")
        value = json.loads(
            text,
            parse_int=JsonNumber,
            parse_float=JsonNumber,
            parse_constant=lambda token: (_ for _ in ()).throw(ValueError(token)),
            object_pairs_hook=_unique_object,
        )
    except VerificationFailure:
        raise
    except (UnicodeError, ValueError, RecursionError, json.JSONDecodeError) as exception:
        raise VerificationFailure("invalid_object", "Input is not one strict JSON value.") from exception
    _check_json(value, 1, maximum_depth, string_limit, array_limit)
    return value


def _unique_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for name, value in pairs:
        if name in result:
            raise VerificationFailure("invalid_object", "Duplicate JSON property.")
        result[name] = value
    return result


def _check_json(value: Any, depth: int, maximum_depth: int, string_limit: int | None,
                array_limit: int | None) -> None:
    if depth > maximum_depth:
        raise VerificationFailure("invalid_object", "JSON nesting exceeds the format limit.")
    if isinstance(value, dict):
        for name, child in value.items():
            _check_string(name, string_limit)
            _check_json(child, depth + 1, maximum_depth, string_limit, array_limit)
    elif isinstance(value, list):
        if array_limit is not None and len(value) > array_limit:
            raise VerificationFailure("invalid_object", "JSON array exceeds the format limit.")
        for child in value:
            _check_json(child, depth + 1, maximum_depth, string_limit, array_limit)
    elif isinstance(value, str):
        _check_string(value, string_limit)
    elif isinstance(value, JsonNumber):
        value.binary64()


def _check_string(value: str, limit: int | None) -> None:
    try:
        value.encode("utf-8", errors="strict")
        units = len(value.encode("utf-16-le", errors="strict")) // 2
    except UnicodeError as exception:
        raise VerificationFailure("invalid_object", "JSON string has an unpaired surrogate.") from exception
    if limit is not None and units > limit:
        raise VerificationFailure("invalid_object", "JSON string exceeds the format limit.")


def canonical_json(value: Any) -> bytes:
    """Return the JCS UTF-8 representation of an already validated JSON value."""

    if value is None:
        return b"null"
    if value is True:
        return b"true"
    if value is False:
        return b"false"
    if isinstance(value, JsonNumber):
        return _number_text(value.binary64()).encode("ascii")
    if isinstance(value, int):
        return str(value).encode("ascii")
    if isinstance(value, str):
        return _string_text(value).encode("utf-8")
    if isinstance(value, list):
        return b"[" + b",".join(canonical_json(item) for item in value) + b"]"
    if isinstance(value, dict):
        properties = sorted(value.items(), key=lambda pair: pair[0].encode("utf-16-be"))
        return b"{" + b",".join(
            _string_text(name).encode("utf-8") + b":" + canonical_json(child)
            for name, child in properties
        ) + b"}"
    raise VerificationFailure("invalid_object", "Unsupported value during canonicalisation.")


def _string_text(value: str) -> str:
    output = ['"']
    for character in value:
        escaped = _ESCAPES.get(character)
        if escaped is not None:
            output.append(escaped)
        elif ord(character) < 0x20:
            output.append(f"\\u{ord(character):04x}")
        else:
            output.append(character)
    output.append('"')
    return "".join(output)


def _number_text(value: float) -> str:
    """Format a finite binary64 value with ECMAScript/JCS exponent thresholds."""

    if not math.isfinite(value):
        raise VerificationFailure("invalid_object", "Non-finite number cannot be canonicalised.")
    if value == 0:
        return "0"
    negative = value < 0
    roundtrip = repr(abs(value)).lower()
    mantissa, marker, exponent_text = roundtrip.partition("e")
    explicit_exponent = int(exponent_text) if marker else 0
    point = mantissa.find(".")
    decimal_position = len(mantissa) if point < 0 else point
    digits = mantissa.replace(".", "")
    leading_zeros = len(digits) - len(digits.lstrip("0"))
    digits = digits[leading_zeros:]
    n = decimal_position + explicit_exponent - leading_zeros
    digits = digits.rstrip("0")
    if not digits:
        return "0"
    if len(digits) <= n <= 21:
        result = digits + "0" * (n - len(digits))
    elif 0 < n <= 21:
        result = digits[:n] + "." + digits[n:]
    elif -6 < n <= 0:
        result = "0." + "0" * (-n) + digits
    else:
        exponent = n - 1
        result = digits[0] + ("." + digits[1:] if len(digits) > 1 else "")
        result += "e" + ("+" if exponent >= 0 else "") + str(exponent)
    return ("-" if negative else "") + result


def without(value: dict[str, Any], *names: str) -> dict[str, Any]:
    return {name: child for name, child in value.items() if name not in names}


def b64u_decode(value: str, error_code: str = "invalid_object") -> bytes:
    if not isinstance(value, str) or not value or len(value) % 4 == 1 or not _B64URL.fullmatch(value):
        raise VerificationFailure(error_code, "Value is not canonical base64url without padding.")
    try:
        decoded = base64.urlsafe_b64decode(value + "=" * ((4 - len(value) % 4) % 4))
    except (ValueError, binascii.Error) as exception:
        raise VerificationFailure(error_code, "Invalid base64url value.") from exception
    if b64u_encode(decoded) != value:
        raise VerificationFailure(error_code, "Base64url trailing bits are not canonical.")
    return decoded


def b64u_encode(value: bytes) -> str:
    return base64.urlsafe_b64encode(value).rstrip(b"=").decode("ascii")


def hash_bytes(value: str, error_code: str = "invalid_object") -> bytes:
    decoded = b64u_decode(value, error_code)
    if len(decoded) != 32:
        raise VerificationFailure(error_code, "A sha-256 hash must decode to 32 bytes.")
    return decoded


def safe_integer(value: Any, error_code: str, *, positive: bool = False) -> int:
    if not isinstance(value, JsonNumber) or not _INTEGER_TOKEN.fullmatch(value.token):
        raise VerificationFailure(error_code, "Expected a canonical JSON integer token.")
    number = int(value.token)
    if number > _SAFE_INTEGER or (positive and number < 1):
        raise VerificationFailure(error_code, "Integer is outside the permitted range.")
    return number


def key_id(public_key: bytes) -> str:
    return "vdo-key:" + b64u_encode(hashlib.sha256(public_key).digest())
