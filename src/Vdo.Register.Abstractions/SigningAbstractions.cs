// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;

namespace Vdo.Register.Abstractions;

public interface ISignatureVerifier
{
    bool Verify(KeyReference key, Signature signature, ReadOnlySpan<byte> preimage);
}

public interface IReceiptSigner
{
    string Suite { get; }

    string KeyId { get; }

    Signature Sign(ReadOnlySpan<byte> preimage);
}
