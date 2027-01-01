// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Hyperledger.Fabric.Protos;

namespace Vdo.Register.Fabric;

/// <summary>Narrow network boundary for deterministic adapter tests and the real Fabric Gateway client.</summary>
public interface IFabricGateway
{
    string ChannelId { get; }

    Task<FabricEvaluation> EvaluateAsync(
        FabricEvaluationRequest request,
        CancellationToken cancellationToken = default);

    Task<FabricSubmission> SubmitAsync(
        FabricSubmissionRequest request,
        CancellationToken cancellationToken = default);

    Task<FabricBlock?> GetBlockAsync(ulong blockNumber, CancellationToken cancellationToken = default);

    Task<FabricTransaction?> GetTransactionAsync(string transactionId, CancellationToken cancellationToken = default);
}

public sealed record FabricEvaluationRequest(string TransactionName, IReadOnlyList<string> Arguments);

public sealed record FabricEvaluation(byte[] Payload, IReadOnlyList<string> RespondingOrganizations);

public sealed record FabricSubmissionRequest(
    string TransactionName,
    IReadOnlyList<string> Arguments,
    string ExpectedEndorsedTransactionId);

public sealed record FabricSubmission(
    string TransactionId,
    ulong BlockNumber,
    string BlockHash,
    TxValidationCode ValidationCode,
    IReadOnlyList<string> EndorsingOrganizations,
    IReadOnlyList<string> CommittingOrganizations,
    byte[] PreparedTransaction,
    byte[] Block);

public sealed record FabricBlock(
    ulong Number,
    string Hash,
    byte[] RawBlock,
    IReadOnlyList<string> CommittingOrganizations);

public sealed record FabricTransaction(
    string TransactionId,
    ulong BlockNumber,
    string BlockHash,
    TxValidationCode ValidationCode,
    IReadOnlyList<string> EndorsingOrganizations,
    IReadOnlyList<string> CommittingOrganizations,
    byte[] PreparedTransaction,
    byte[] Block);

public sealed class FabricGatewayException : Exception
{
    public FabricGatewayException(string errorCode)
        : base("The Fabric gateway rejected or could not complete the request.")
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}
