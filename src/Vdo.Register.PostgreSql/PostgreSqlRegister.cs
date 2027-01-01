// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.PostgreSql;

/// <summary>Register adapter backed by the append-only PostgreSQL schema and its stored functions.</summary>
public sealed partial class PostgreSqlRegister : IRegister
{
    public const int MaxPageSize = 1_000;
    public const string ProtocolVersion = "vdo-sql-register-v1";

    private readonly string _connectionString;
    private readonly Guid _networkId;
    private readonly ISignatureVerifier _signatureVerifier;
    private readonly IReceiptSigner _receiptSigner;
    private readonly TimeProvider _timeProvider;
    private readonly PostgreSqlRegisterOptions _options;
    private readonly IPostgreSqlWriteHook? _writeHook;
    private readonly RegisterReference? _registerBindingOverride;

    public PostgreSqlRegister(
        string connectionString,
        string network,
        ISignatureVerifier signatureVerifier,
        IReceiptSigner receiptSigner,
        PostgreSqlRegisterOptions? options = null,
        TimeProvider? timeProvider = null)
        : this(connectionString, network, signatureVerifier, receiptSigner, options, timeProvider, null)
    {
    }

    internal PostgreSqlRegister(
        string connectionString,
        string network,
        ISignatureVerifier signatureVerifier,
        IReceiptSigner receiptSigner,
        PostgreSqlRegisterOptions? options,
        TimeProvider? timeProvider,
        IPostgreSqlWriteHook? writeHook,
        RegisterReference? registerBindingOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(network);
        ArgumentNullException.ThrowIfNull(signatureVerifier);
        ArgumentNullException.ThrowIfNull(receiptSigner);
        if (!Guid.TryParseExact(network, "D", out _networkId))
        {
            throw new ArgumentException("The PostgreSQL register network must be a UUID in canonical D format.", nameof(network));
        }

        _connectionString = connectionString;
        Network = _networkId.ToString("D");
        _signatureVerifier = signatureVerifier;
        _receiptSigner = receiptSigner;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new PostgreSqlRegisterOptions();
        _options.Validate();
        _writeHook = writeHook;
        _registerBindingOverride = registerBindingOverride;
    }

    public string Network { get; }

    private static void RequireIdempotencyKey(string value, string errorCode)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256)
        {
            throw new RegisterException(errorCode);
        }
    }

    private static void ValidateObjectAndEvent(VdoObject value, VdoHistoryEvent historyEvent)
    {
        VdoModelValidator.ValidateObject(value);
        VdoModelValidator.ValidateEvent(historyEvent);
        HashBindings.ValidateEventHash(historyEvent);
    }

    private static void ValidateEvent(VdoHistoryEvent value, string expectedPreviousHash)
    {
        VdoModelValidator.ValidateEvent(value);
        HashBindings.ValidateEventHash(value);
        _ = Base64Url.DecodeHash(expectedPreviousHash, RegisterErrorCodes.InvalidEvent);
    }

    private static void ValidatePage(long afterSequence, int limit)
    {
        if (afterSequence < -1 || afterSequence > VdoConstants.MaxSafeInteger || limit is < 1 or > MaxPageSize)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidEvent);
        }
    }

    private void RequireRegister(RegisterReference register)
    {
        if (_registerBindingOverride is not null)
        {
            if (register != _registerBindingOverride)
            {
                throw new RegisterException(RegisterErrorCodes.PolicyDenied);
            }
            return;
        }

        if (register.Track != "postgresql" || register.ProtocolVersion != ProtocolVersion ||
            !Guid.TryParseExact(register.Network, "D", out var network) || network != _networkId)
        {
            throw new RegisterException(RegisterErrorCodes.PolicyDenied);
        }
    }

    private void VerifyObjectSignature(VdoObject value)
    {
        var objectHash = HashBindings.ComputeObjectHash(value);
        Verify(value.Issuer, value.IssuerSignature, HashBindings.ObjectSignaturePreimage(objectHash));
    }

    private void VerifyEventSignature(VdoHistoryEvent value)
    {
        var signature = value.Signatures.SingleOrDefault(item =>
            item.KeyId == value.Actor.KeyId && item.Suite == value.Actor.Suite);
        if (signature is null)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }

        Verify(value.Actor, signature, HashBindings.EventSignaturePreimage(Base64Url.DecodeHash(value.EventHash)));
    }

    private void Verify(KeyReference key, Signature signature, ReadOnlySpan<byte> preimage)
    {
        if (signature.KeyId != key.KeyId || signature.Suite != key.Suite ||
            !_signatureVerifier.Verify(key, signature, preimage))
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }
    }

    private PreparedWrite PrepareWrite(
        string operation,
        string idempotencyKey,
        byte[] requestHash,
        VdoObject value,
        VdoHistoryEvent historyEvent,
        string? expectedPreviousHash,
        KeyReference owner)
    {
        var observedAt = Now();
        var placeholder = new VdoReceipt(
            "postgresql",
            Network,
            ProtocolVersion,
            value.ObjectId,
            historyEvent.EventHash,
            historyEvent.Sequence,
            "authoritative",
            FinalityStatus.Final,
            observedAt,
            JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["isolation"] = "serializable",
            }),
            Base64Url.Encode(new byte[32]),
            new Signature(_receiptSigner.Suite, _receiptSigner.KeyId, Base64Url.Encode([0])));
        var receiptHash = Base64Url.Encode(HashBindings.ComputeReceiptHash(placeholder));
        var signature = _receiptSigner.Sign(HashBindings.ReceiptSignaturePreimage(Base64Url.DecodeHash(receiptHash)));
        if (signature.Suite != _receiptSigner.Suite || signature.KeyId != _receiptSigner.KeyId)
        {
            throw new RegisterException(RegisterErrorCodes.InvalidSignature);
        }

        var receipt = placeholder with { ReceiptHash = receiptHash, ReceiptSignature = signature };
        HashBindings.ValidateReceiptHash(receipt);
        return new PreparedWrite(
            operation,
            idempotencyKey,
            requestHash,
            value,
            historyEvent,
            expectedPreviousHash,
            owner.KeyId,
            VdoJson.SerializeObject(value),
            VdoJson.SerializeEvent(historyEvent),
            receipt,
            VdoJson.SerializeReceipt(receipt));
    }

    private DateTimeOffset Now()
    {
        var now = _timeProvider.GetUtcNow();
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    private static RegisterException Error(
        string code,
        Guid objectId,
        VdoHead? head = null,
        string? expected = null)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["object_id"] = objectId.ToString("D"),
        };
        if (head is not null)
        {
            details["actual_head_event_hash"] = head.EventHash;
            details["actual_head_sequence"] = head.Sequence.ToString(CultureInfo.InvariantCulture);
        }

        if (expected is not null)
        {
            details["expected_previous_hash"] = expected;
        }

        return new RegisterException(code, details);
    }

    private static RegisterException MapFormat(VdoFormatException exception, Guid? objectId) =>
        objectId.HasValue && objectId.Value != Guid.Empty
            ? Error(exception.ErrorCode, objectId.Value)
            : new RegisterException(exception.ErrorCode);

    private static RegisterException MapReadPostgresException(PostgresException exception, Guid objectId)
    {
        var code = exception.SqlState switch
        {
            "VDO01" => RegisterErrorCodes.InvalidEvent,
            "VDO02" => RegisterErrorCodes.AlreadyExists,
            "VDO03" => RegisterErrorCodes.NotFound,
            "VDO04" => RegisterErrorCodes.Revoked,
            "VDO05" => RegisterErrorCodes.StaleHead,
            "VDO06" => RegisterErrorCodes.ConflictingTransfer,
            "VDO07" => RegisterErrorCodes.IdempotencyConflict,
            "VDO08" or "42501" => RegisterErrorCodes.PolicyDenied,
            "23505" => RegisterErrorCodes.AlreadyExists,
            "23502" or "23503" or "23514" or "23P01" => RegisterErrorCodes.InvalidEvent,
            "40001" or "40P01" or "57P01" or "57014" => RegisterErrorCodes.RegisterUnavailable,
            _ => RegisterErrorCodes.Internal,
        };
        return Error(code, objectId);
    }

    private static void RequireCanonicalBytes(byte[] expected, byte[] actual, string errorCode)
    {
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            throw new RegisterException(errorCode);
        }
    }

    private sealed record PreparedWrite(
        string Operation,
        string IdempotencyKey,
        byte[] RequestHash,
        VdoObject Object,
        VdoHistoryEvent Event,
        string? ExpectedPreviousHash,
        string OwnerKeyId,
        byte[] CanonicalObject,
        byte[] CanonicalEvent,
        VdoReceipt Receipt,
        byte[] CanonicalReceipt);

    private sealed record StoredState(VdoObject Object, string ObjectHash, List<VdoHistoryEvent> Events, VdoHead Head);

    private sealed record StoredWriteResult(
        long RegisterSequence,
        long Sequence,
        byte[] EventHash,
        string Status,
        byte[] CanonicalReceipt,
        bool Replayed);
}
