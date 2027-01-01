// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Hyperledger.Fabric.Protos;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Fabric;

/// <summary>A signing callback for the live client. Private keys remain outside this library.</summary>
public interface IFabricIdentitySigner
{
    byte[] Sign(ReadOnlySpan<byte> message);
}

public sealed class FabricGrpcGatewayOptions
{
    public required string Endpoint { get; init; }
    public required string ChannelId { get; init; }
    public required string ChaincodeName { get; init; }
    public required string MspId { get; init; }
    public required byte[] CertificatePem { get; init; }
    public required IFabricIdentitySigner Signer { get; init; }
    public bool UseTls { get; init; } = true;
    public byte[]? TlsRootCertificatePem { get; init; }
    public string TlsServerName { get; init; } = "peer0.org1.synthetic.test";
    public IReadOnlyList<string> EndorsingOrganizations { get; init; } = ["Org1MSP", "Org2MSP"];
}

/// <summary>Real Fabric Gateway gRPC client. Constructing it does not contact a network.</summary>
public sealed class FabricGrpcGateway : IFabricGateway, IDisposable
{
    private readonly FabricGrpcGatewayOptions _options;
    private readonly GrpcChannel _channel;
    private readonly Gateway.GatewayClient _client;
    private readonly byte[] _identity;

    public FabricGrpcGateway(FabricGrpcGatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ChannelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ChaincodeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.MspId);
        ArgumentNullException.ThrowIfNull(options.CertificatePem);
        ArgumentNullException.ThrowIfNull(options.Signer);
        if (options.CertificatePem.Length == 0 || options.EndorsingOrganizations.Count == 0)
        {
            throw new ArgumentException("A Fabric identity and endorsing organisations are required.", nameof(options));
        }
        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out Uri? endpoint) ||
            endpoint.Host is not ("localhost" or "127.0.0.1" or "::1") ||
            options.UseTls && options.TlsRootCertificatePem is null)
        {
            throw new ArgumentException("The live gateway is restricted to loopback and requires an explicit local TLS root.", nameof(options));
        }
        _options = options;
        _identity = new SerializedIdentity { Mspid = options.MspId, IdBytes = ByteString.CopyFrom(options.CertificatePem) }.ToByteArray();
        _channel = GrpcChannel.ForAddress(options.Endpoint, new GrpcChannelOptions { HttpHandler = CreateHandler(options) });
        _client = new Gateway.GatewayClient(_channel);
    }

    public string ChannelId => _options.ChannelId;

    public async Task<FabricEvaluation> EvaluateAsync(FabricEvaluationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            (string transactionId, SignedProposal proposal) = CreateProposal(_options.ChaincodeName, request.TransactionName, request.Arguments);
            EvaluateResponse response = await _client.EvaluateAsync(new EvaluateRequest
            {
                TransactionId = transactionId,
                ChannelId = ChannelId,
                ProposedTransaction = proposal,
                TargetOrganizations = { _options.EndorsingOrganizations },
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (response.Result.Status != 200)
            {
                throw ProtocolError(response.Result.Message);
            }
            return new FabricEvaluation(response.Result.Payload.ToByteArray(), _options.EndorsingOrganizations);
        }
        catch (RpcException exception)
        {
            throw MapRpc(exception);
        }
    }

    public async Task<FabricSubmission> SubmitAsync(FabricSubmissionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            (string transactionId, SignedProposal proposal) = CreateProposal(_options.ChaincodeName, request.TransactionName, request.Arguments);
            EndorseResponse endorsed = await _client.EndorseAsync(new EndorseRequest
            {
                TransactionId = transactionId,
                ChannelId = ChannelId,
                ProposedTransaction = proposal,
                EndorsingOrganizations = { _options.EndorsingOrganizations },
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            Envelope prepared = endorsed.PreparedTransaction ?? throw new FabricGatewayException(RegisterErrorCodes.Internal);
            string[] endorsers = FabricWire.ReadEndorsingOrganizations(prepared);
            prepared.Signature = ByteString.CopyFrom(_options.Signer.Sign(prepared.Payload.ToByteArray()));
            await _client.SubmitAsync(new SubmitRequest
            {
                TransactionId = transactionId,
                ChannelId = ChannelId,
                PreparedTransaction = prepared,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var statusRequest = new CommitStatusRequest { TransactionId = transactionId, ChannelId = ChannelId, Identity = ByteString.CopyFrom(_identity) };
            byte[] statusBytes = statusRequest.ToByteArray();
            CommitStatusResponse status = await _client.CommitStatusAsync(new SignedCommitStatusRequest
            {
                Request = ByteString.CopyFrom(statusBytes),
                Signature = ByteString.CopyFrom(_options.Signer.Sign(statusBytes)),
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            FabricBlock? block = await GetBlockAsync(status.BlockNumber, cancellationToken).ConfigureAwait(false);
            if (block is null)
            {
                throw new FabricGatewayException(RegisterErrorCodes.RegisterUnavailable);
            }
            return new FabricSubmission(transactionId, status.BlockNumber, block.Hash, status.Result, endorsers,
                block.CommittingOrganizations, prepared.ToByteArray(), block.RawBlock);
        }
        catch (RpcException exception)
        {
            throw MapRpc(exception);
        }
    }

    public async Task<FabricBlock?> GetBlockAsync(ulong blockNumber, CancellationToken cancellationToken = default)
    {
        byte[] payload = await EvaluateSystem("GetBlockByNumber", [ChannelId, blockNumber.ToString(CultureInfo.InvariantCulture)], cancellationToken).ConfigureAwait(false);
        Block block = Block.Parser.ParseFrom(payload);
        if (block.Header is null || block.Header.Number != blockNumber)
        {
            throw new FabricGatewayException(RegisterErrorCodes.Internal);
        }
        return new FabricBlock(blockNumber, FabricWire.BlockHash(block.Header), block.ToByteArray(), FabricWire.ReadCommittingOrganizations(block));
    }

    public async Task<FabricTransaction?> GetTransactionAsync(string transactionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        try
        {
            byte[] transactionBytes = await EvaluateSystem("GetTransactionByID", [ChannelId, transactionId], cancellationToken).ConfigureAwait(false);
            var processed = ProcessedTransaction.Parser.ParseFrom(transactionBytes);
            byte[] blockBytes = await EvaluateSystem("GetBlockByTxID", [ChannelId, transactionId], cancellationToken).ConfigureAwait(false);
            Block block = Block.Parser.ParseFrom(blockBytes);
            if (block.Header is null)
            {
                throw new FabricGatewayException(RegisterErrorCodes.Internal);
            }
            string[] committers = FabricWire.ReadCommittingOrganizations(block);
            string[] endorsers = FabricWire.ReadEndorsingOrganizations(processed.TransactionEnvelope);
            return new FabricTransaction(transactionId, block.Header.Number, FabricWire.BlockHash(block.Header), processed.ValidationCode,
                endorsers, committers, processed.TransactionEnvelope.ToByteArray(), block.ToByteArray());
        }
        catch (FabricGatewayException exception) when (exception.ErrorCode == RegisterErrorCodes.NotFound)
        {
            return null;
        }
    }

    public void Dispose() => _channel.Dispose();

    private async Task<byte[]> EvaluateSystem(string function, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            (string transactionId, SignedProposal proposal) = CreateProposal("qscc", function, arguments);
            EvaluateResponse response = await _client.EvaluateAsync(new EvaluateRequest
            {
                TransactionId = transactionId,
                ChannelId = ChannelId,
                ProposedTransaction = proposal,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (response.Result.Status != 200)
            {
                throw ProtocolError(response.Result.Message);
            }
            return response.Result.Payload.ToByteArray();
        }
        catch (RpcException exception)
        {
            throw MapRpc(exception);
        }
    }

    private static SocketsHttpHandler CreateHandler(FabricGrpcGatewayOptions options)
    {
        var handler = new SocketsHttpHandler();
        if (!options.UseTls)
        {
            return handler;
        }
        using X509Certificate2 root = X509Certificate2.CreateFromPem(
            Encoding.UTF8.GetString(options.TlsRootCertificatePem!));
        handler.SslOptions.TargetHost = options.TlsServerName;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        {
            if (certificate is null)
            {
                return false;
            }
            using X509Certificate2 remote = X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));
            using var customChain = new X509Chain();
            customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            customChain.ChainPolicy.CustomTrustStore.Add(root);
            return customChain.Build(remote);
        };
        return handler;
    }

    private (string TransactionId, SignedProposal Proposal) CreateProposal(string chaincode, string function, IReadOnlyList<string> arguments)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(24);
        var signatureHeader = new SignatureHeader { Creator = ByteString.CopyFrom(_identity), Nonce = ByteString.CopyFrom(nonce) };
        byte[] transactionDigest = SHA256.HashData([.. nonce, .. _identity]);
        string transactionId = Convert.ToHexString(transactionDigest).ToLowerInvariant();
        var input = new ChaincodeInput();
        input.Args.Add(ByteString.CopyFromUtf8(function));
        foreach (string argument in arguments)
        {
            input.Args.Add(ByteString.CopyFromUtf8(argument));
        }
        var proposalPayload = new ChaincodeProposalPayload { Input = input.ToByteString() };
        var channelHeader = new ChannelHeader
        {
            Type = 3,
            Version = 0,
            ChannelId = ChannelId,
            TxId = transactionId,
            Epoch = 0,
            Timestamp = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
            Extension = new ChaincodeHeaderExtension { ChaincodeId = new ChaincodeID { Name = chaincode } }.ToByteString(),
        };
        var proposal = new Proposal
        {
            Header = new Header { ChannelHeader = channelHeader.ToByteString(), SignatureHeader = signatureHeader.ToByteString() }.ToByteString(),
            Payload = proposalPayload.ToByteString(),
        };
        byte[] proposalBytes = proposal.ToByteArray();
        return (transactionId, new SignedProposal
        {
            ProposalBytes = ByteString.CopyFrom(proposalBytes),
            Signature = ByteString.CopyFrom(_options.Signer.Sign(proposalBytes)),
        });
    }

    private static FabricGatewayException ProtocolError(string message)
    {
        const string marker = "VDO:";
        int position = message.IndexOf(marker, StringComparison.Ordinal);
        string code = position >= 0 ? message[(position + marker.Length)..].Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)[0] : string.Empty;
        return new FabricGatewayException(code switch
        {
            RegisterErrorCodes.InvalidObject or RegisterErrorCodes.InvalidEvent or RegisterErrorCodes.InvalidSignature or
            RegisterErrorCodes.PolicyDenied or RegisterErrorCodes.NotFound or RegisterErrorCodes.AlreadyExists or
            RegisterErrorCodes.ConflictingTransfer or RegisterErrorCodes.StaleHead or RegisterErrorCodes.Revoked or
            RegisterErrorCodes.WrongOwner or RegisterErrorCodes.IdempotencyConflict or RegisterErrorCodes.UnsupportedVersion or
            RegisterErrorCodes.UnsupportedAlgorithm => code,
            _ => RegisterErrorCodes.RegisterUnavailable,
        });
    }

    private static FabricGatewayException MapRpc(RpcException exception) => exception.StatusCode switch
    {
        StatusCode.PermissionDenied or StatusCode.Unauthenticated or StatusCode.FailedPrecondition => new FabricGatewayException(RegisterErrorCodes.PolicyDenied),
        _ when exception.Message.Contains("MVCC_READ_CONFLICT", StringComparison.Ordinal) => new FabricGatewayException(RegisterErrorCodes.ConflictingTransfer),
        _ when exception.Message.Contains("VDO:", StringComparison.Ordinal) => ProtocolError(exception.Message),
        _ => new FabricGatewayException(RegisterErrorCodes.RegisterUnavailable),
    };
}

internal static class FabricWire
{
    internal static string[] ReadEndorsingOrganizations(Envelope envelope)
    {
        Payload payload = Payload.Parser.ParseFrom(envelope.Payload);
        Transaction transaction = Transaction.Parser.ParseFrom(payload.Data);
        return transaction.Actions.SelectMany(action =>
        {
            ChaincodeActionPayload actionPayload = ChaincodeActionPayload.Parser.ParseFrom(action.Payload);
            return actionPayload.Action.Endorsements.Select(endorsement =>
                SerializedIdentity.Parser.ParseFrom(endorsement.Endorser).Mspid);
        }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    internal static string[] ReadCommittingOrganizations(Block block)
    {
        if (block.Metadata.Metadata.Count == 0)
        {
            return [];
        }
        Hyperledger.Fabric.Protos.Metadata metadata = Hyperledger.Fabric.Protos.Metadata.Parser.ParseFrom(block.Metadata.Metadata[0]);
        return metadata.Signatures.Select(signature =>
            SerializedIdentity.Parser.ParseFrom(SignatureHeader.Parser.ParseFrom(signature.SignatureHeader).Creator).Mspid)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    internal static string BlockHash(BlockHeader header)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(header.Number);
            writer.WriteOctetString(header.PreviousHash.ToByteArray());
            writer.WriteOctetString(header.DataHash.ToByteArray());
        }
        return Convert.ToHexString(SHA256.HashData(writer.Encode())).ToLowerInvariant();
    }
}
