// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Text;

namespace Vdo.Core;

public static class HashBindings
{
    public static byte[] ComputeObjectHash(VdoObject value)
    {
        VdoModelValidator.ValidateObject(value);
        return Hash(VdoConstants.ObjectHashDomain, JcsCanonicalizer.CanonicalizeValue(JsonModelMaps.Object(value, includeSignature: false)));
    }

    public static byte[] ComputeEventHash(VdoHistoryEvent value)
    {
        VdoModelValidator.ValidateEvent(value);
        return Hash(VdoConstants.EventHashDomain, JcsCanonicalizer.CanonicalizeValue(JsonModelMaps.Event(value, includeHashAndSignatures: false)));
    }

    public static byte[] ComputeReceiptHash(VdoReceipt value)
    {
        VdoModelValidator.ValidateReceipt(value);
        return Hash(VdoConstants.ReceiptHashDomain, JcsCanonicalizer.CanonicalizeValue(JsonModelMaps.Receipt(value, includeHashAndSignature: false)));
    }

    public static byte[] ComputeProofHash(VdoProof value)
    {
        VdoModelValidator.ValidateProofShape(value);
        return Hash(VdoConstants.ProofHashDomain, JcsCanonicalizer.CanonicalizeValue(JsonModelMaps.Proof(value, includeHashAndSignature: false)));
    }

    public static void ValidateEventHash(VdoHistoryEvent value) =>
        ValidateHash(value.EventHash, ComputeEventHash(value), VdoErrorCodes.InvalidEvent, "event_hash");

    public static void ValidateReceiptHash(VdoReceipt value) =>
        ValidateHash(value.ReceiptHash, ComputeReceiptHash(value), VdoErrorCodes.InvalidObject, "receipt_hash");

    public static void ValidateProofHash(VdoProof value) =>
        ValidateHash(value.ProofHash, ComputeProofHash(value), VdoErrorCodes.InvalidObject, "proof_hash");

    public static byte[] ObjectSignaturePreimage(byte[] objectHash) => Preimage(VdoConstants.ObjectSignatureDomain, objectHash);

    public static byte[] EventSignaturePreimage(byte[] eventHash) => Preimage(VdoConstants.EventSignatureDomain, eventHash);

    public static byte[] ReceiptSignaturePreimage(byte[] receiptHash) => Preimage(VdoConstants.ReceiptSignatureDomain, receiptHash);

    public static byte[] ProofSignaturePreimage(byte[] proofHash) => Preimage(VdoConstants.ProofSignatureDomain, proofHash);

    public static byte[] HybridSignaturePreimage(byte[] classicalPreimage, KeyReference key)
    {
        ArgumentNullException.ThrowIfNull(classicalPreimage);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Suite != VdoConstants.Ed25519MLDsa44V1)
        {
            throw new VdoFormatException(VdoErrorCodes.UnsupportedAlgorithm, "The hybrid preimage requires the hybrid signature profile.");
        }

        var domain = Encoding.ASCII.GetBytes(VdoConstants.HybridSignatureDomain);
        var binding = Encoding.ASCII.GetBytes(key.Suite + "\0" + key.KeyId + "\0");
        var result = new byte[domain.Length + binding.Length + classicalPreimage.Length];
        domain.CopyTo(result, 0);
        binding.CopyTo(result, domain.Length);
        classicalPreimage.CopyTo(result, domain.Length + binding.Length);
        return result;
    }

    private static byte[] Hash(string domain, byte[] canonicalJson)
    {
        var domainBytes = Encoding.ASCII.GetBytes(domain);
        var input = new byte[domainBytes.Length + canonicalJson.Length];
        domainBytes.CopyTo(input, 0);
        canonicalJson.CopyTo(input, domainBytes.Length);
        return SHA256.HashData(input);
    }

    private static byte[] Preimage(string domain, byte[] hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (hash.Length != 32)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "A signature preimage requires a 32-byte sha-256 hash.");
        }

        var domainBytes = Encoding.ASCII.GetBytes(domain);
        var result = new byte[domainBytes.Length + hash.Length];
        domainBytes.CopyTo(result, 0);
        hash.CopyTo(result, domainBytes.Length);
        return result;
    }

    private static void ValidateHash(string encoded, byte[] expected, string errorCode, string fieldName)
    {
        var actual = Base64Url.DecodeHash(encoded, errorCode);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
        {
            throw new VdoFormatException(errorCode, $"{fieldName} does not match the canonical hash binding.");
        }
    }
}
