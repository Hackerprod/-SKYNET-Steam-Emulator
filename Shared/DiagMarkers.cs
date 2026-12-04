namespace SKYNET.Diag;

/// <summary>
/// The text prefixes of the hook log lines that the launcher's problem diagnosis reads. The hook writes its lines with these constants and the launcher matches
/// with the same ones, so reformatting a line changes both sides (and a hook check asserts the written text) instead of silently blinding a detector.
/// `internal`, constants only: compiled into the hook and into the launcher, no API.
/// </summary>
internal static class DiagMarkers
{
    public const string GcSend = "GC SendMessage type=";
    public const string GcRetrieve = "GC Retrieve type=";
    public const string GcExchange = "GC exchange msg=";
    public const string GcExchangeStatus = " status=";
    public const string GcExchangeBytes = " bytes=";
    public const string SessionOk = "session ok steamId=";
    public const string SessionPost = "session POST status=";
    public const string SessionReset = "session reset";
    public const string StallGap = "STALL-GAP ";
    public const string StallProcess = "STALL-PROCESS ";
    public const string StallEnd = "STALL-END ";
    public const string StallGameThread = "stall: game thread os=";
    public const string ShimArmed = "shim armed:";
    public const string ShimFatal = "ERROR SHIM-FATAL";
    public const string HookFatal = "HOOK FATAL";
    public const string Unhandled = "UNHANDLED EXCEPTION";
    public const string ShimWarn = "SHIM-WARN";
    /// <summary>`HTTP &lt;method&gt; &lt;endpoint&gt; failed: &lt;ExceptionType&gt;` (ServerClient.Send) and `GET &lt;endpoint&gt; failed: &lt;error&gt;` (ServerClient.Download).</summary>
    public const string HttpFailPrefix = "HTTP ";
    public const string GetFailPrefix = "GET ";
    public const string FailedInfix = " failed: ";
    /// <summary>`[UGC] &lt;method&gt; &lt;endpoint&gt; -> HTTP &lt;status&gt;` (SteamUGC.DefaultServer).</summary>
    public const string UgcPrefix = "[UGC] ";
    public const string UgcHttpInfix = " -> HTTP ";
    /// <summary>Endpoint paths of the Workshop calls, the only calls the ugc-failure detector counts.</summary>
    public const string WorkshopPath = "api/workshop/";
}
