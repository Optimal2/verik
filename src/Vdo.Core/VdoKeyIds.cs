// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;

namespace Vdo.Core;

public static class VdoKeyIds
{
    public static string FromPublicKey(ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.IsEmpty)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "A public key must not be empty.");
        }

        return "vdo-key:" + Base64Url.Encode(SHA256.HashData(publicKey));
    }
}
