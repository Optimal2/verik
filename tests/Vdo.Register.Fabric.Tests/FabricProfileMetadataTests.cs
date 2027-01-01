// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;

namespace Vdo.Register.Fabric.Tests;

public sealed class FabricProfileMetadataTests
{
    [Fact]
    public void Committed_profile_declares_fabric_v1_and_no_external_guarantee()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "test-vectors", "registers", "fabric", "receipt-profile-v1.json");
        using JsonDocument vector = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal("fabric", vector.RootElement.GetProperty("track").GetString());
        Assert.Equal(FabricRegister.ProtocolVersion, vector.RootElement.GetProperty("protocol_version").GetString());
        Assert.Equal("VALID", vector.RootElement.GetProperty("required_validation_code").GetString());
        Assert.Equal(FabricReceiptVerifier.VerifiedGuarantee, vector.RootElement.GetProperty("verified_guarantee").GetString());
        Assert.Equal(2, vector.RootElement.GetProperty("minimum_synthetic_endorsers").GetInt32());
    }
}
