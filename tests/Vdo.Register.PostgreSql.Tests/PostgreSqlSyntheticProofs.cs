// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text.Json;
using Vdo.Core;
using Vdo.Register.Abstractions;
using Vdo.Register.Conformance;

namespace Vdo.Register.PostgreSql.Tests;

internal static class PostgreSqlSyntheticProofs
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    public static VdoReceipt CreateIssueReceipt(IssueCommand command, string network)
    {
        var signer = new SyntheticSignatureProvider();
        var placeholder = new VdoReceipt(
            "postgresql",
            network,
            PostgreSqlRegister.ProtocolVersion,
            command.Object.ObjectId,
            command.Event.EventHash,
            0,
            "authoritative",
            FinalityStatus.Final,
            FixedTime,
            JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["isolation"] = "serializable",
            }),
            Base64Url.Encode(new byte[32]),
            new Signature(signer.Suite, signer.KeyId, Base64Url.Encode([0])));
        var receiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(placeholder));
        return placeholder with
        {
            ReceiptHash = receiptHash,
            ReceiptSignature = signer.Sign(HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(receiptHash))),
        };
    }

    public static async Task<byte[]> ExportDeterministicProofAsync(
        PostgreSqlRegister register,
        Guid objectId)
    {
        var objectRecord = await register.GetObject(objectId);
        var history = await register.GetHistory(objectId, -1, PostgreSqlRegister.MaxPageSize);
        Assert.Null(history.NextAfterSequence);
        var headRecord = await register.GetHead(objectId);
        var head = new VdoHead(headRecord.Sequence, headRecord.EventHash, headRecord.State, headRecord.Owner);
        var receipt = await register.GetReceipt(objectId, headRecord.EventHash);
        var exporter = SyntheticSignatureProvider.CreateKey("synthetic-proof-exporter");
        var unsigned = new VdoProof(
            VdoConstants.ProofFormat,
            Guid.Parse("d6f69a53-3f4e-4b7d-aae2-c895f7261e0b"),
            FixedTime,
            objectRecord.Object,
            history.Events,
            head,
            [receipt],
            exporter,
            Base64Url.Encode(new byte[32]),
            SyntheticSignatureProvider.Placeholder(exporter));
        var proofHash = HashBindings.ComputeProofHash(unsigned);
        var withHash = unsigned with { ProofHash = Base64Url.Encode(proofHash) };
        var proof = withHash with
        {
            ProofSignature = SyntheticSignatureProvider.Sign(
                exporter, HashBindings.ProofSignaturePreimage(proofHash)),
        };
        _ = VdoProofValidator.ValidateStructureAndHashes(proof);
        return VdoJson.SerializeProof(proof);
    }
}
