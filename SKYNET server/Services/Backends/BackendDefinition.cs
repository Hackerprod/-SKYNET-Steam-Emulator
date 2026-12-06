namespace SKYNET_server.Services.Backends;

/// <summary>
/// One backend module as described by its <c>backend.json</c>. A definition with <see cref="Error"/> set is listed but claims no host.
/// <see cref="Conflicts"/> names hosts that another module (smaller id) already owns.
/// <see cref="EncryptedAppTickets"/> (manifest <c>encryptedAppTickets</c>, default false) opts the module in to Steam encrypted app ticket identity: the server keeps a ticket key for each of its apps.
/// </summary>
public sealed record BackendDefinition(
    string Id,
    string Name,
    bool Enabled,
    IReadOnlyList<uint> AppIds,
    IReadOnlyList<string> Hosts,
    string RootPath,
    string? Error,
    IReadOnlyList<string> Conflicts,
    bool EncryptedAppTickets = false)
{
    public string MainScriptPath => Path.Combine(RootPath, "main.ts");

    public string FixturesPath => Path.Combine(RootPath, "fixtures");

    /// <summary>The hosts this module actually owns: none when it is disabled or broken.</summary>
    public bool Claims => Enabled && Error == null;
}
