using SKYNET_server.Services.HostApi;
using System.Text;
using SKYNET_server.Services.Networking;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// Host functions of a WebSocket event: <c>beWsEvent</c> describes it, <c>beWsAccept</c> decides an <c>open</c>, <c>beWsSend</c>, <c>beWsSendBinary</c> and <c>beWsClose</c> queue what the relay
/// sends after the handler returns. Outside a WebSocket event they fail like any host function does (the handler ends in the 500 or 1011 path).
/// </summary>
internal sealed class BackendWebSocketApi : IBackendHostApi
{
    private const int MaxReasonBytes = 123;

    private readonly BackendExchangeSlot _slot;

    public BackendWebSocketApi(BackendExchangeSlot slot)
    {
        _slot = slot;
    }

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beWsEvent", _ => Event());
        yield return ("beWsAccept", _ => Accept());
        yield return ("beWsSend", args => Send(new BackendWsOutput(false, Encoding.UTF8.GetBytes(BackendArgs.String(args, 0, "beWsSend.text")))));
        yield return ("beWsSendBinary", args => Send(new BackendWsOutput(true, (byte[])BackendArgs.Bytes(args, 0, "beWsSendBinary.bytes").Clone())));
        yield return ("beWsClose", Close);
    }

    private BackendWsExchange Require() => _slot.Require().Ws ?? throw new InvalidOperationException("no websocket event is being handled");

    private TsValue Event()
    {
        var ws = Require();
        var value = new TsObject("BeWsEvent");
        value.SetField("kind", TsValue.FromString(ws.Kind));
        value.SetField("connId", TsValue.FromInt32(ws.ConnId));
        value.SetField("binary", TsValue.FromBool(ws.Binary));
        value.SetField("text", ws.Text == null ? TsValue.Null : TsValue.FromString(ws.Text));
        value.SetField("bytes", ws.Bytes == null ? TsValue.Null : BackendArgs.Bytes((byte[])ws.Bytes.Clone()));
        value.SetField("code", TsValue.FromInt32(ws.Code));
        value.SetField("reason", TsValue.FromString(ws.Reason));
        value.SetField("clean", TsValue.FromBool(ws.Clean));
        return new TsObjectValue(value);
    }

    private TsValue Accept()
    {
        var exchange = _slot.Require();
        var ws = Require();
        if (ws.Kind != "open")
        {
            throw new InvalidOperationException("beWsAccept: only valid while handling open");
        }

        exchange.Response = null;
        ws.Accepted = true;
        return TsValue.Void;
    }

    private TsValue Send(BackendWsOutput output)
    {
        var ws = Require();
        if (ws.CloseCode != null)
        {
            throw new InvalidOperationException("beWsSend: the connection was already closed in this event");
        }

        if (ws.Sends.Count >= ws.MaxSends)
        {
            throw new InvalidOperationException("beWsSend: more than " + ws.MaxSends + " frames in one event");
        }

        ws.Sends.Add(output);
        return TsValue.Void;
    }

    private TsValue Close(TsValue[] args)
    {
        var ws = Require();
        var code = BackendArgs.Int(args, 0, "beWsClose.code");
        var reason = BackendArgs.String(args, 1, "beWsClose.reason");
        if (!WebSocketFrameWriter.IsValidCloseCode(code))
        {
            throw new InvalidOperationException("beWsClose.code: " + code + " is not a close code that may be sent");
        }

        if (Encoding.UTF8.GetByteCount(reason) > MaxReasonBytes)
        {
            throw new InvalidOperationException("beWsClose.reason: longer than " + MaxReasonBytes + " bytes");
        }

        if (ws.CloseCode != null)
        {
            throw new InvalidOperationException("beWsClose: the connection was already closed in this event");
        }

        ws.CloseCode = code;
        ws.CloseReason = reason;
        return TsValue.Void;
    }
}
