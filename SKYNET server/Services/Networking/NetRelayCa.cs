using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// The relay's certificate authority and the per-host leaf certificates it signs.
/// The CA (RSA 2048, 100 years) is generated once and persisted in <c>&lt;folder&gt;\ca.pfx</c> (empty password) and <c>ca.cer</c>.
/// </summary>
public sealed class NetRelayCa : IDisposable
{
    public const string Subject = "CN=SKYNET Net Relay CA";

    private readonly X509Certificate2 _ca;
    private readonly RSA _leafKey;
    private readonly ConcurrentDictionary<string, Lazy<X509Certificate2>> _leaves = new(StringComparer.OrdinalIgnoreCase);

    public NetRelayCa(string folder)
    {
        Directory.CreateDirectory(folder);
        var pfxPath = Path.Combine(folder, "ca.pfx");
        if (!File.Exists(pfxPath))
        {
            Create(folder, pfxPath);
        }

        _ca = new X509Certificate2(File.ReadAllBytes(pfxPath), (string?)null, X509KeyStorageFlags.Exportable);
        CaDer = _ca.Export(X509ContentType.Cert);

        // One key shared by every leaf: generating an RSA key per host costs far more than the signature and can exceed a client's connect timeout.
        _leafKey = RSA.Create(2048);
    }

    /// <summary>DER of the CA certificate only (never the private key).</summary>
    public byte[] CaDer { get; }

    public string Thumbprint => _ca.Thumbprint.ToUpperInvariant();

    public DateTime NotAfter => _ca.NotAfter;

    public X509Certificate2 CaCertificate => _ca;

    private static void Create(string folder, string pfxPath)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(Subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var self = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(100));
        File.WriteAllBytes(Path.Combine(folder, "ca.cer"), self.Export(X509ContentType.Cert));
        File.WriteAllBytes(pfxPath, self.Export(X509ContentType.Pfx));
    }

    /// <summary>Leaf certificate for a DNS name or IP literal (cached, lower/upper case insensitive).</summary>
    public X509Certificate2 GetLeaf(string name)
    {
        return _leaves.GetOrAdd(name, n => new Lazy<X509Certificate2>(() => MakeLeaf(n))).Value;
    }

    private X509Certificate2 MakeLeaf(string name)
    {
        var request = new CertificateRequest("CN=" + (name.Length > 64 ? name[..64] : name), _leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(name, out var ip))
        {
            san.AddIpAddress(ip);
        }
        else
        {
            san.AddDnsName(name);
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(_ca, true, false));

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        serial[0] |= 0x01;
        var notBefore = DateTimeOffset.UtcNow.AddHours(-1);
        var notAfter = new DateTimeOffset(_ca.NotAfter).AddDays(-1);
        using var signed = request.Create(_ca, notBefore, notAfter, serial);
        using var withKey = signed.CopyWithPrivateKey(_leafKey);

        // A certificate built in memory carries an ephemeral CNG key that SslStream server authentication on Windows can refuse.
        // Re-importing the PFX with Exportable only (no PersistKeySet: no key file is left behind) yields a usable key.
        return new X509Certificate2(withKey.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }

    public void Dispose()
    {
        foreach (var leaf in _leaves.Values)
        {
            if (leaf.IsValueCreated)
            {
                leaf.Value.Dispose();
            }
        }

        _leafKey.Dispose();
        _ca.Dispose();
    }
}
