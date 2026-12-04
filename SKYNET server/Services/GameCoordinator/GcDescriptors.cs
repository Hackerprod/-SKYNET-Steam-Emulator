namespace SKYNET_server.Services;

/// <summary>What the admin page knows about one game coordinator, independent of how it is implemented.</summary>
/// <param name="Kind">"script" (a GC/&lt;appId&gt; folder) or "built-in" (a C# coordinator).</param>
/// <param name="Source">Where it comes from, relative to the coordinator root (for example the folder name).</param>
/// <param name="Fingerprint">Short hash of what the runtime is built from, so an edit shows as a change.</param>
/// <param name="Error">Set when the coordinator is installed but cannot be loaded (for example a broken manifest).</param>
public sealed record GcDescriptor(
    uint AppId,
    string DisplayName,
    string Kind,
    string Source,
    string Fingerprint,
    IReadOnlyList<string> HostServices,
    string? Error);

/// <summary>Runtime facts a coordinator implementation can report about one app.</summary>
public sealed record GcRuntimeInfo(
    bool Loaded,
    DateTime? LoadedAtUtc,
    string? LastError,
    DateTime? LastErrorAtUtc,
    DateTime? LastOkAtUtc,
    long ErrorCount);

/// <summary>
/// Optional capability of a coordinator plugin: it lists the coordinators it serves and can drop or re-allow the runtime of one.
/// A future built-in coordinator implements the same interface; nothing here knows any game.
/// </summary>
public interface IGameCoordinatorDescriptorSource
{
    IReadOnlyList<GcDescriptor> Describe();

    GcRuntimeInfo? GetRuntimeInfo(uint appId);

    /// <summary>Waits for the message in flight of this app, then disposes its runtime and refuses to build a new one.</summary>
    void Unload(uint appId);

    /// <summary>Allows the runtime of this app to be built again (it is rebuilt lazily by its next message).</summary>
    void Reload(uint appId);
}
