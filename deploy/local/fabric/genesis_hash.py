#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

"""Compute Fabric's ASN.1 DER SHA-256 header hash from a local genesis block."""
import hashlib
import pathlib
import sys


def fields(data):
    offset = 0
    while offset < len(data):
        tag, offset = varint(data, offset)
        number, wire = tag >> 3, tag & 7
        if wire == 0:
            value, offset = varint(data, offset)
            yield number, value
        elif wire == 2:
            length, offset = varint(data, offset)
            yield number, data[offset:offset + length]
            offset += length
        else:
            raise ValueError("Unsupported protobuf wire type")


def varint(data, offset):
    value = 0
    shift = 0
    while True:
        byte = data[offset]
        offset += 1
        value |= (byte & 127) << shift
        if byte < 128:
            return value, offset
        shift += 7
        if shift > 63:
            raise ValueError("Invalid varint")


def length(value):
    if value < 128:
        return bytes([value])
    raw = value.to_bytes((value.bit_length() + 7) // 8, "big")
    return bytes([0x80 | len(raw)]) + raw


def tlv(tag, value):
    return bytes([tag]) + length(len(value)) + value


def integer(value):
    raw = value.to_bytes(max(1, (value.bit_length() + 7) // 8), "big")
    if raw[0] & 128:
        raw = b"\0" + raw
    return tlv(2, raw)


def main():
    if len(sys.argv) != 2:
        raise SystemExit("Usage: genesis_hash.py <genesis.block>")
    block = dict(fields(pathlib.Path(sys.argv[1]).read_bytes()))
    header = dict(fields(block[1]))
    encoded = tlv(0x30, integer(header.get(1, 0)) + tlv(4, header.get(2, b"")) + tlv(4, header[3]))
    print(hashlib.sha256(encoded).hexdigest())


if __name__ == "__main__":
    main()
