using System.Security.Cryptography.X509Certificates;

namespace SKYNET.Client.Services;

/// <summary>
/// The server's net relay CA in the current user's trusted root store. Windows asks its own confirmation when a root is added to or removed from CurrentUser\Root.
/// The store belongs to this Windows user: a game that runs as another or an elevated account looks at a different store and does not trust the relay.
/// </summary>
public static class NetRelayCa
{
    public const string Subject = "CN=SKYNET Net Relay CA";

    private static X509Store Open(OpenFlags flags)
    {
        var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(flags);
        return store;
    }

    public static bool IsInstalled(string thumbprint)
    {
        var store = Open(OpenFlags.ReadOnly);
        try { return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false).Count > 0; }
        finally { store.Close(); }
    }

    /// <summary>True when a certificate with the relay CA's subject is in the store (any thumbprint).</summary>
    public static bool AnyInstalled()
    {
        var store = Open(OpenFlags.ReadOnly);
        try { foreach (var c in store.Certificates) if (c.Subject == Subject) return true; return false; }
        finally { store.Close(); }
    }

    public static string Thumbprint(byte[] der) => new X509Certificate2(der).Thumbprint ?? "";

    public static void Install(byte[] der)
    {
        var store = Open(OpenFlags.ReadWrite);
        try { store.Add(new X509Certificate2(der)); }
        finally { store.Close(); }
    }

    /// <summary>Removes every certificate with the relay CA's subject; returns how many.</summary>
    public static int RemoveAll()
    {
        var store = Open(OpenFlags.ReadWrite);
        try
        {
            var n = 0;
            foreach (var c in store.Certificates.Cast<X509Certificate2>().Where(c => c.Subject == Subject).ToList()) { store.Remove(c); n++; }
            return n;
        }
        finally { store.Close(); }
    }
}
