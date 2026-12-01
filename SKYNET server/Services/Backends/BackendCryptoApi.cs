using System.Security.Cryptography;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>Host functions for hashing, randomness and RSA encryption (<c>pkcs1</c> = PKCS#1 v1.5, <c>oaep</c> = OAEP with SHA-1). Nothing here signs or stores keys. A public key or data that RSA cannot use gives null.</summary>
internal sealed class BackendCryptoApi : IBackendHostApi
{
    private const int MaxRandomBytes = 4096;

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beSha256", a => BackendArgs.Bytes(SHA256.HashData(BackendArgs.Bytes(a, 0, "beSha256.bytes"))));
        yield return ("beHmacSha256", a => BackendArgs.Bytes(HMACSHA256.HashData(BackendArgs.Bytes(a, 0, "beHmacSha256.key"), BackendArgs.Bytes(a, 1, "beHmacSha256.data"))));
        yield return ("beRandomBytes", a => BackendArgs.Bytes(RandomBytes(BackendArgs.Int(a, 0, "beRandomBytes.count"))));
        yield return ("beRsaEncrypt", a => RsaEncrypt(
            BackendArgs.String(a, 0, "beRsaEncrypt.publicKeyPem"), BackendArgs.Bytes(a, 1, "beRsaEncrypt.data"), BackendArgs.String(a, 2, "beRsaEncrypt.padding")));
    }

    private static byte[] RandomBytes(int count)
    {
        if (count is < 0 or > MaxRandomBytes)
        {
            throw new InvalidOperationException("beRandomBytes.count must be 0.." + MaxRandomBytes);
        }

        return RandomNumberGenerator.GetBytes(count);
    }

    private static TsValue RsaEncrypt(string pem, byte[] data, string padding)
    {
        var mode = padding switch
        {
            "pkcs1" => RSAEncryptionPadding.Pkcs1,
            "oaep" => RSAEncryptionPadding.OaepSHA1,
            _ => throw new InvalidOperationException("beRsaEncrypt.padding must be \"pkcs1\" or \"oaep\""),
        };
        return BackendArgs.Input(() =>
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            return BackendArgs.Bytes(rsa.Encrypt(data, mode));
        });
    }
}
