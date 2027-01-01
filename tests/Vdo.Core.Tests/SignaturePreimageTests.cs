// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using Vdo.Core;

namespace Vdo.Core.Tests;

public sealed class SignaturePreimageTests
{
    [Fact]
    public void PublicSignaturePreimagesUseExactDomainsAndRawHashBytes()
    {
        var hash = Enumerable.Range(0, 32).Select(index => (byte)index).ToArray();
        AssertPreimage(VdoConstants.ObjectSignatureDomain, hash, HashBindings.ObjectSignaturePreimage(hash));
        AssertPreimage(VdoConstants.EventSignatureDomain, hash, HashBindings.EventSignaturePreimage(hash));
        AssertPreimage(VdoConstants.ReceiptSignatureDomain, hash, HashBindings.ReceiptSignaturePreimage(hash));
        AssertPreimage(VdoConstants.ProofSignatureDomain, hash, HashBindings.ProofSignaturePreimage(hash));
        Assert.Equal("jcs-rfc8785", VdoConstants.Canonicalization);
    }

    private static void AssertPreimage(string domain, byte[] hash, byte[] actual)
    {
        var expected = Encoding.ASCII.GetBytes(domain).Concat(hash).ToArray();
        Assert.Equal(expected, actual);
    }
}
