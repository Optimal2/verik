// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Hyperledger.Fabric.Protos;

namespace Vdo.Register.Fabric;

public sealed class SimulatedFabricIdentity : IDisposable
{
    private readonly ECDsa _privateKey;

    public SimulatedFabricIdentity(string mspId)
    {
        MspId = mspId;
        _privateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=synthetic-" + mspId, _privateKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        Certificate = request.CreateSelfSigned(
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));
        CertificatePem = Certificate.ExportCertificatePem();
        Identity = new SerializedIdentity { Mspid = mspId, IdBytes = ByteString.CopyFromUtf8(CertificatePem) };
    }

    public string MspId { get; }
    public X509Certificate2 Certificate { get; }
    public string CertificatePem { get; }
    public SerializedIdentity Identity { get; }

    public byte[] Sign(byte[] message) => _privateKey.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    public void Dispose()
    {
        Certificate.Dispose();
        _privateKey.Dispose();
    }
}
