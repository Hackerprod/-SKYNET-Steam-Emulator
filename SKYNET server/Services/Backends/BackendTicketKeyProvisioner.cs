namespace SKYNET_server.Services.Backends;

/// <summary>
/// Creates the encrypted app ticket key of every app of an enabled module that opted in with <c>encryptedAppTickets</c>. Modules without
/// the flag change nothing: their apps keep answering AccessDenied until an operator writes a key. Idempotent; never logs a key.
/// </summary>
public sealed class BackendTicketKeyProvisioner
{
    private readonly BackendCatalog _catalog;
    private readonly EncryptedAppTicketKeyStore _keys;

    public BackendTicketKeyProvisioner(BackendCatalog catalog, EncryptedAppTicketKeyStore keys)
    {
        _catalog = catalog;
        _keys = keys;
    }

    /// <summary>Startup step: every app of every claiming, opted-in module. Returns how many apps now have a key.</summary>
    public int EnsureAll()
    {
        var ready = 0;
        foreach (var definition in _catalog.List().Where(d => d.Claims && d.EncryptedAppTickets))
        {
            foreach (var appId in definition.AppIds.Distinct())
            {
                if (_keys.EnsureKey(appId))
                {
                    ready++;
                }
            }
        }

        return ready;
    }

    /// <summary>Right before a ticket is issued: covers a module enabled or added after startup.</summary>
    public void EnsureFor(uint appId)
    {
        if (_catalog.ForApp(appId).Any(d => d.EncryptedAppTickets))
        {
            _keys.EnsureKey(appId);
        }
    }
}
