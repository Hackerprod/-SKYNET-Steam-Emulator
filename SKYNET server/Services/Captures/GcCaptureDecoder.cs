using System.Text.Json;

namespace SKYNET_server.Services.Captures;

/// <summary>
/// Names and decodes recorded game-coordinator messages with the same message catalog and generated contracts the GC console uses.
/// A message is only named or decoded for an app the reader selected: numbering is per game.
/// </summary>
public sealed class GcCaptureDecoder
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly GameCoordinatorScriptPlugin _plugin;
    private readonly GameCoordinatorProtoCodec _codec;
    private readonly GameCoordinatorMessageDecoder _decoder;
    private readonly object _gate = new();
    private DateTime _loadedUtc;
    private Dictionary<uint, GameCoordinatorAppDefinition> _apps = new();

    public GcCaptureDecoder(GameCoordinatorScriptPlugin plugin, GameCoordinatorProtoCodec codec, GameCoordinatorMessageDecoder decoder)
    {
        _plugin = plugin;
        _codec = codec;
        _decoder = decoder;
    }

    /// <summary>Configured GC apps (id and name), refreshed at most every half minute.</summary>
    public List<(uint AppId, string Name)> Apps()
    {
        lock (_gate)
        {
            Refresh();
            return _apps.Values.OrderBy(a => a.AppId).Select(a => (a.AppId, a.Name)).ToList();
        }
    }

    /// <summary>The catalog name of a message type for the app, or null.</summary>
    public string? NameOf(uint appId, uint messageType)
    {
        lock (_gate)
        {
            Refresh();
            return appId != 0 && _apps.TryGetValue(appId, out var app) && app.MessageTypes.TryGetValue(messageType, out var d)
                ? d.DisplayName
                : null;
        }
    }

    /// <summary>Decodes a protobuf body with the app's contracts; the JSON is indented.</summary>
    public bool TryDecode(uint appId, uint messageType, byte[] body, out string typeName, out string json, out string reason)
    {
        typeName = string.Empty;
        json = string.Empty;
        reason = "no GC app selected";
        GameCoordinatorAppDefinition? app;
        lock (_gate)
        {
            Refresh();
            _apps.TryGetValue(appId, out app);
        }

        if (app == null)
        {
            return false;
        }

        try
        {
            _codec.ConfigureApp(app, typeof(GameCoordinatorScriptPlugin).Assembly);
            if (!_decoder.TryDecode(_plugin, appId, messageType, body, out typeName, out var compact, out reason))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(compact);
            json = JsonSerializer.Serialize(doc.RootElement, Indented);
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message.Length <= 300 ? ex.Message : ex.Message[..300];
            return false;
        }
    }

    private void Refresh()
    {
        if (DateTime.UtcNow - _loadedUtc < TimeSpan.FromSeconds(30))
        {
            return;
        }

        try
        {
            _apps = _plugin.ListApps().ToDictionary(a => a.AppId);
        }
        catch (Exception)
        {
            _apps = new Dictionary<uint, GameCoordinatorAppDefinition>();
        }

        _loadedUtc = DateTime.UtcNow;
    }
}
