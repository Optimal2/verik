# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Small bounded protobuf wire reader for the Fabric messages named by the specification."""

from __future__ import annotations

from dataclasses import dataclass


class WireError(ValueError):
    pass


@dataclass(frozen=True)
class WireField:
    wire_type: int
    value: int | bytes


Message = dict[int, list[WireField]]


def parse(data: bytes) -> Message:
    result: Message = {}
    offset = 0
    while offset < len(data):
        key, offset = _varint(data, offset)
        number, wire_type = key >> 3, key & 7
        if number == 0:
            raise WireError("Protobuf field zero is invalid.")
        if wire_type == 0:
            value, offset = _varint(data, offset)
        elif wire_type == 1:
            value, offset = bytes(data[offset:offset + 8]), offset + 8
            if len(value) != 8:
                raise WireError("Truncated fixed64 field.")
        elif wire_type == 2:
            length, offset = _varint(data, offset)
            if length > len(data) - offset:
                raise WireError("Truncated length-delimited field.")
            value = bytes(data[offset:offset + length])
            offset += length
        elif wire_type == 5:
            value, offset = bytes(data[offset:offset + 4]), offset + 4
            if len(value) != 4:
                raise WireError("Truncated fixed32 field.")
        else:
            raise WireError("Unsupported or deprecated protobuf wire type.")
        result.setdefault(number, []).append(WireField(wire_type, value))
    return result


def _varint(data: bytes, offset: int) -> tuple[int, int]:
    value = 0
    for index in range(10):
        if offset >= len(data):
            raise WireError("Truncated varint.")
        byte = data[offset]
        offset += 1
        if index == 9 and byte > 1:
            raise WireError("Varint exceeds 64 bits.")
        value |= (byte & 0x7f) << (7 * index)
        if byte < 128:
            return value, offset
    raise WireError("Unterminated varint.")


def one(message: Message, number: int, wire_type: int = 2) -> int | bytes:
    fields = [item for item in message.get(number, []) if item.wire_type == wire_type]
    if not fields:
        raise WireError(f"Required protobuf field {number} is missing.")
    return fields[-1].value


def all_bytes(message: Message, number: int) -> list[bytes]:
    values = [item.value for item in message.get(number, []) if item.wire_type == 2]
    if any(not isinstance(item, bytes) for item in values):
        raise WireError("Expected bytes fields.")
    return values  # type: ignore[return-value]


def bytes_field(message: Message, number: int) -> bytes:
    value = one(message, number, 2)
    if not isinstance(value, bytes):
        raise WireError("Expected a bytes field.")
    return value


def uint_field(message: Message, number: int) -> int:
    value = one(message, number, 0)
    if not isinstance(value, int):
        raise WireError("Expected an unsigned integer field.")
    return value


def text_field(message: Message, number: int) -> str:
    try:
        return bytes_field(message, number).decode("utf-8", errors="strict")
    except UnicodeError as exception:
        raise WireError("Protobuf string is not strict UTF-8.") from exception


def submessage(data: bytes) -> Message:
    return parse(data)
