namespace SKYNET.Client.Models;

/// <summary>Answer of GET api/netrelay/info (the relay always runs; Listening is false when its port could not be bound).</summary>
public sealed class NetRelayInfo
{
    public bool Listening { get; set; }
    public int Port { get; set; }
    public string CaThumbprint { get; set; } = "";
    public string CaSubject { get; set; } = "";
}

/// <summary>One backend module of the server that is enabled for a game (GET api/backends/for-app/{appId}).</summary>
public sealed class BackendModuleInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Hosts { get; set; } = new();
}

/// <summary>Answer of GET api/backends/for-app/{appId}: the enabled modules of the server for the game.</summary>
public sealed class BackendsForApp
{
    public uint AppId { get; set; }
    public List<BackendModuleInfo> Modules { get; set; } = new();
}

/// <summary>One stored file of a capture session on the server (gc, net or flows).</summary>
public sealed class CaptureFileInfo
{
    public long Records { get; set; }
    public long Bytes { get; set; }
    public string? LastUtc { get; set; }
}

/// <summary>Answer of GET api/captures/&lt;session&gt;/info.</summary>
public sealed class CaptureInfo
{
    public string Session { get; set; } = "";
    public Dictionary<string, CaptureFileInfo> Files { get; set; } = new();

    public long Records(string file) => Files.TryGetValue(file, out var f) ? f.Records : 0;
}

/// <summary>Answer of GET api/games/{appId}/compat: how the launcher must start a game that needs it ({} = no hint, the default start).</summary>
public sealed class GameCompatHint
{
    /// <summary>Modules the game must have loaded before the hook is injected (the game is started normally, not suspended); empty = inject at process start.</summary>
    public List<string> InjectAfterModules { get; set; } = new();

    /// <summary>Wait after the modules are loaded, before injecting (0 = <see cref="Services.HookInjector.DefaultSettleMs"/>).</summary>
    public int InjectSettleMs { get; set; }

    public string? Note { get; set; }
}
