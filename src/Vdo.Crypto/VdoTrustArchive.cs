// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using Vdo.Core;

namespace Vdo.Crypto;

public static class VdoTrustRoles
{
    public const string Issuer = "issuer";
    public const string Owner = "owner";
    public const string Register = "register";
    public const string Exporter = "exporter";
}

public sealed record VdoTrustedKey(
    string KeyId,
    string Suite,
    string PublicKey,
    string Role,
    string Network,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    string? Successor,
    DateTimeOffset? CompromisedFrom = null)
{
    internal KeyReference Reference => new(KeyId, Suite, PublicKey);
}

/// <summary>An immutable, validated trust policy. Validity intervals are [valid_from, valid_to).</summary>
public sealed class VdoTrustArchive
{
    public const string FormatV1 = "vdo-trust-archive-v1";
    public const string FormatV2 = "vdo-trust-archive-v2";
    private readonly Dictionary<string, VdoTrustedKey> _keys;

    public VdoTrustArchive(
        int version,
        IEnumerable<VdoTrustedKey> keys,
        VdoSignatureSuiteRegistry? registry = null,
        string format = FormatV1)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (format is not (FormatV1 or FormatV2))
        {
            throw new VdoFormatException(VdoErrorCodes.UnsupportedVersion, "Unsupported trust archive format.");
        }
        if (version <= 0)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust archive version must be a positive integer.");
        }

        var keyArray = keys.ToArray();
        if (keyArray.Length is 0 or > 4096)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "A trust archive must contain between 1 and 4096 keys.");
        }

        var map = new Dictionary<string, VdoTrustedKey>(StringComparer.Ordinal);
        var suiteRegistry = registry ?? VdoSignatureSuiteRegistry.Default;
        foreach (var key in keyArray)
        {
            ValidateKey(key, suiteRegistry);
            if (format == FormatV1 && key.CompromisedFrom is not null)
            {
                throw new VdoFormatException(
                    VdoErrorCodes.InvalidObject,
                    "compromised_from requires the v2 trust archive format.");
            }

            if (!map.TryAdd(key.KeyId, key))
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, $"Duplicate trusted key_id: {key.KeyId}");
            }
        }

        foreach (var key in keyArray)
        {
            if (key.Successor is null)
            {
                continue;
            }

            if (!map.TryGetValue(key.Successor, out var successor))
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, $"Successor {key.Successor} is missing from the same archive.");
            }

            if (key.ValidTo is null || successor.ValidFrom != key.ValidTo ||
                successor.Role != key.Role || successor.Network != key.Network || successor.KeyId == key.KeyId)
            {
                throw new VdoFormatException(
                    VdoErrorCodes.InvalidObject,
                    "A successor must be a different key with the same role/network and valid_from equal to the predecessor's valid_to.");
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var current = key;
            while (current.Successor is not null)
            {
                if (!visited.Add(current.KeyId))
                {
                    throw new VdoFormatException(VdoErrorCodes.InvalidObject, "A successor chain contains a cycle.");
                }

                current = map[current.Successor];
            }
        }

        Version = version;
        Format = format;
        Keys = keyArray;
        _keys = map;
    }

    public int Version { get; }
    public string Format { get; }
    public IReadOnlyList<VdoTrustedKey> Keys { get; }

    internal VdoTrustedKey Resolve(KeyReference reference, string role, string network, DateTimeOffset policyTime)
    {
        if (!_keys.TryGetValue(reference.KeyId, out var key) ||
            key.Suite != reference.Suite || key.PublicKey != reference.PublicKey)
        {
            throw CryptoFailures.InvalidSignature("The mathematically identified key is not present in the trust archive and is untrusted.");
        }

        return Authorize(key, role, network, policyTime);
    }

    internal VdoTrustedKey Resolve(Signature signature, string? role, string network, DateTimeOffset policyTime)
    {
        if (!_keys.TryGetValue(signature.KeyId, out var key) || key.Suite != signature.Suite)
        {
            throw CryptoFailures.InvalidSignature("The signature does not resolve to an exact trusted key in the archive.");
        }

        if (role is not null)
        {
            return Authorize(key, role, network, policyTime);
        }

        var networkMatches = key.Network == network || (key.Network == "*" && key.Role != VdoTrustRoles.Register);
        if (!networkMatches || policyTime < key.ValidFrom || (key.ValidTo is not null && policyTime >= key.ValidTo))
        {
            throw CryptoFailures.InvalidSignature("An additional signing key is outside its network or event-time trust policy.");
        }

        RejectCompromised(key, policyTime);
        return key;
    }

    /// <summary>
    /// Authorises only an explicitly archived issuer successor for a revoke. Other callers retain the
    /// original-issuer rule unless they supply this trust-aware policy to history replay.
    /// </summary>
    public bool IsAuthorizedIssuerSuccessor(VdoObject value, VdoHistoryEvent historyEvent)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(historyEvent);
        if (historyEvent.Operation != "revoke" || historyEvent.Actor == value.Issuer)
        {
            return false;
        }

        try
        {
            _ = Resolve(historyEvent.Actor, VdoTrustRoles.Issuer, value.Register.Network, historyEvent.OccurredAt);
            if (!_keys.TryGetValue(value.Issuer.KeyId, out var current) ||
                current.Suite != value.Issuer.Suite || current.PublicKey != value.Issuer.PublicKey ||
                current.Role != VdoTrustRoles.Issuer)
            {
                return false;
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (current.Successor is not null && visited.Add(current.KeyId))
            {
                current = _keys[current.Successor];
                if (current.KeyId == historyEvent.Actor.KeyId)
                {
                    return true;
                }
            }

            return false;
        }
        catch (VdoFormatException)
        {
            return false;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
    }

    private static VdoTrustedKey Authorize(VdoTrustedKey key, string role, string network, DateTimeOffset policyTime)
    {
        var networkMatches = key.Network == network || (key.Network == "*" && role != VdoTrustRoles.Register);
        if (key.Role != role || !networkMatches)
        {
            throw CryptoFailures.InvalidSignature("The trusted key is not authorised for this role and network.");
        }

        if (policyTime < key.ValidFrom || (key.ValidTo is not null && policyTime >= key.ValidTo))
        {
            throw CryptoFailures.InvalidSignature("The key is outside its trust policy validity window at the declared event time.");
        }

        RejectCompromised(key, policyTime);
        return key;
    }

    private static void RejectCompromised(VdoTrustedKey key, DateTimeOffset policyTime)
    {
        if (key.CompromisedFrom is not null && policyTime >= key.CompromisedFrom.Value)
        {
            throw CryptoFailures.InvalidSignature(
                $"The key {key.KeyId} is compromised from {VdoTime.Format(key.CompromisedFrom.Value)} and cannot authorise an event at or after that time.");
        }
    }

    private static void ValidateKey(VdoTrustedKey key, VdoSignatureSuiteRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Role is not (VdoTrustRoles.Issuer or VdoTrustRoles.Owner or VdoTrustRoles.Register or VdoTrustRoles.Exporter))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trusted key role has a non-canonical value.");
        }

        if (string.IsNullOrWhiteSpace(key.Network))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trusted key network must not be empty.");
        }

        if (key.ValidFrom.Offset != TimeSpan.Zero ||
            (key.ValidTo is not null && key.ValidTo.Value.Offset != TimeSpan.Zero) ||
            (key.CompromisedFrom is not null && key.CompromisedFrom.Value.Offset != TimeSpan.Zero))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust validity and compromise timestamps must be UTC.");
        }

        if (key.ValidTo is not null && key.ValidTo <= key.ValidFrom)
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust valid_to must be later than valid_from.");
        }

        if (key.Successor is not null && string.IsNullOrWhiteSpace(key.Successor))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "A successor key_id must not be empty.");
        }

        var suite = registry.Get(key.Suite);
        var publicKey = Base64Url.Decode(key.PublicKey);
        if (publicKey.Length != suite.PublicKeyLength || key.KeyId != VdoKeyIds.FromPublicKey(publicKey))
        {
            throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trusted key bytes, suite length and key_id do not match.");
        }

        try
        {
            _ = suite.CreateKeyReference(publicKey);
        }
        catch (Exception exception) when (exception is VdoFormatException or CryptographicException or
            PlatformNotSupportedException or ArgumentException)
        {
            throw new VdoFormatException(
                VdoErrorCodes.InvalidObject,
                "The trusted public key is not a valid key for its declared suite.",
                exception);
        }
    }
}

/// <summary>Thread-safe monotonic replacement of a local trust archive.</summary>
public sealed class VdoTrustArchiveStore
{
    private readonly Lock _lock = new();

    public VdoTrustArchiveStore(VdoTrustArchive initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        Current = initial;
    }

    public VdoTrustArchive Current { get; private set; }

    public VdoTrustArchive Replace(VdoTrustArchive candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (_lock)
        {
            if (candidate.Version <= Current.Version)
            {
                throw new VdoFormatException(
                    VdoErrorCodes.UnsupportedVersion,
                    "Trust archive rollback or replay is refused; the version must increase.");
            }

            if (candidate.Version != Current.Version + 1)
            {
                throw new VdoFormatException(VdoErrorCodes.InvalidObject, "Trust archive versions must advance by exactly one.");
            }

            Current = candidate;
            return Current;
        }
    }
}
