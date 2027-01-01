// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using Vdo.Core;

namespace Vdo.Register.ScooterCoin;

/// <summary>Commitment bytes shared by simulator and node-backed anchor construction.</summary>
public static class ScooterCoinCommitments
{
    private static readonly byte[] AnchorPrefix = Encoding.ASCII.GetBytes(ScooterCoinTransactions.AnchorProtocol + "\0");

    public static byte[] CreateAnchorPayload(string eventHash)
    {
        byte[] hash = Base64Url.DecodeHash(eventHash);
        byte[] payload = new byte[AnchorPrefix.Length + hash.Length];
        AnchorPrefix.CopyTo(payload, 0);
        hash.CopyTo(payload, AnchorPrefix.Length);
        return payload;
    }
}
