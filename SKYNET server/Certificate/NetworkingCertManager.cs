using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using ProtoBuf;

namespace SKYNET_server.Certificate;

// Port of the reference coordinator's NetworkingCertManager. Builds and signs a
// CMsgSteamDatagramCertificate with typed protobuf classes instead of hand-written
// wire tags. The Dota steamnetworkingsockets.dll must be patched with the matching
// CA public key (FEAA97C3...), whose Steam key-id is the constant below.
public static class NetworkingCertManager
{
    public const ulong CaKeyId = 14779564839147732469;

    public static (byte[] cert, byte[] signature) BuildSignedCert(
        byte[] keyData, ulong steamId, uint appId, Ed25519PrivateKeyParameters caPrivate)
    {
        uint now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        uint expiry = (uint)DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();

        var certificate = new SteamDatagramCertificateMessage
        {
            KeyType = SteamDatagramCertificateMessage.EKeyType.ED25519,
            KeyData = keyData,
            LegacySteamId = steamId,
            LegacyIdentityBinary = new SteamNetworkingIdentityLegacyBinaryMessage
            {
                SteamId = steamId
            },
            IdentityString = $"steamid:{steamId}",
            TimeCreated = now,
            TimeExpiry = expiry
        };
        if (appId != 0)
        {
            certificate.AppIds.Add(appId);
        }

        byte[] cert = certificate.Serialize();

        var signer = new Ed25519Signer();
        signer.Init(true, caPrivate);
        signer.BlockUpdate(cert, 0, cert.Length);
        byte[] signature = signer.GenerateSignature();

        return (cert, signature);
    }
}
