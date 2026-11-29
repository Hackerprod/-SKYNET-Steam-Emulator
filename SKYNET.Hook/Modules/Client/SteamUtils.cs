using SKYNET.Iface;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>ISteamUtils (every version): API call results, app id, language, server time, images (avatars, achievement icons: the Images registry), overlay notification settings, idle/battery/app-active time, CheckFileSignature and the gamepad text input (the overlay text box). The floating keyboard (ShowFloatingGamepadTextInput) stays a default slot: it types into the game's own field, which the overlay cannot do.</summary>
internal static class SteamUtils
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "IsAPICallCompleted": return (o, r) => { var ok = Hub.IsCallCompleted((ulong)r[1], out var f); if (r[2] != 0) Marshal.WriteByte((IntPtr)r[2], (byte)(f ? 1 : 0)); return ok ? 1 : 0; };
            case "GetAPICallFailureReason": return (o, r) => -1;
            case "GetAPICallResult": return (o, r) => { var ok = Hub.GetCallResult((ulong)r[1], (IntPtr)r[2], (int)r[3], (int)r[4], out var f); if (r[5] != 0) Marshal.WriteByte((IntPtr)r[5], (byte)(f ? 1 : 0)); return ok ? 1 : 0; };
            case "GetServerRealTime": return (o, r) => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            case "GetAppID": return (o, r) => Srv.C.ReportedAppId;
            case "GetConnectedUniverse": return (o, r) => 1;
            case "GetSteamUILanguage": return (o, r) => (long)N.Str(Srv.C.Language);
            case "GetIPCountry": return (o, r) => (long)N.Str("US");
            case "SetOverlayNotificationPosition": return (o, r) => SetOverlayNotificationPosition(r);
            case "SetOverlayNotificationInset": return (o, r) => SetOverlayNotificationInset(r);
            case "IsOverlayEnabled": return (o, r) => 1;
            case "GetImageSize": return (o, r) => GetImageSize(r);
            case "GetImageRGBA": return (o, r) => GetImageRGBA(r);
            case "GetSecondsSinceAppActive": return (o, r) => (uint)Math.Min(uint.MaxValue, Active.Elapsed.TotalSeconds);
            case "GetSecondsSinceComputerActive": return (o, r) => SecondsSinceComputerActive();
            case "GetCurrentBatteryPower": return (o, r) => BatteryPower();
            case "CheckFileSignature": return (o, r) => { var c = Hub.NewCall(o.Gs); Hub.CompleteCall(c, 705, BitConverter.GetBytes(1)); return (long)c; };   // CheckFileSignature_t: ValidSignature
            case "ShowGamepadTextInput": { var existing = row.ParamNames.Length > 4; return (o, r) => ShowGamepadTextInput(o, r, existing); }   // v005/006 have no existing text
            case "GetEnteredGamepadTextLength": return (o, r) => EnteredTextLength();
            case "GetEnteredGamepadTextInput": return (o, r) => EnteredText((IntPtr)r[1], (uint)r[2]);
            case "DismissGamepadTextInput": return (o, r) => OverlayHost.DismissTextInput() ? 1 : 0;
        }
        return null;
    }

    // ---- time, battery, file signature ----

    private static readonly System.Diagnostics.Stopwatch Active = System.Diagnostics.Stopwatch.StartNew();   // since the first use of the interface

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus { public byte AcLine, BatteryFlag, Percent, Flags; public int LifeTime, FullLifeTime; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);

    /// <summary>uint32 GetSecondsSinceComputerActive(): seconds since the last keyboard/mouse input of the session (0 when unknown).</summary>
    public static long SecondsSinceComputerActive()
    {
        var i = new LastInput { Size = 8 };
        return GetLastInputInfo(ref i) ? ((uint)Environment.TickCount - i.Time) / 1000 : 0;
    }

    /// <summary>uint8 GetCurrentBatteryPower(): 255 on AC power, without a battery or when unknown, else the charge percentage.</summary>
    public static long BatteryPower()
    {
        try { if (GetSystemPowerStatus(out var s) && s.AcLine != 1 && (s.BatteryFlag & 128) == 0 && s.Percent <= 100) return s.Percent; } catch { }
        return 255;
    }

    // ---- gamepad text input: the overlay's text box (OverlayKind.TextInput) ----

    private static readonly object TextGate = new object();
    private static bool _textPending, _textHas;
    private static string _text = "";

    /// <summary>bool ShowGamepadTextInput(mode, lineMode, description, uint32 charMax[, existingText]): GamepadTextInputDismissed_t (714) when the box closes; false while one is open or charMax is 0.</summary>
    private static long ShowGamepadTextInput(IfaceObj o, long[] r, bool hasExisting)
    {
        var mode = (int)r[1]; var lineMode = (int)r[2]; var description = N.ReadStr(r[3]); var max = (uint)r[4]; var existing = hasExisting ? N.ReadStr(r[5]) : "";
        if (max == 0) return 0;
        lock (TextGate) { if (_textPending) return 0; _textPending = true; _textHas = false; _text = ""; }
        var gs = o.Gs;
        var shown = OverlayHost.TextInput(description, max, existing, lineMode == 1, mode == 1, (submitted, text) =>
        {
            uint bytes = 0;
            lock (TextGate) { _textPending = false; _textHas = submitted; _text = submitted ? text ?? "" : ""; if (submitted) bytes = (uint)Encoding.UTF8.GetByteCount(_text) + 1; }
            Hub.Post(714, N.Struct(12, b => { b[0] = (byte)(submitted ? 1 : 0); N.W32(b, 4, (int)bytes); N.W32(b, 8, (int)Srv.C.ReportedAppId); }), gs);   // GamepadTextInputDismissed_t
        });
        if (!shown) lock (TextGate) _textPending = false;
        return shown ? 1 : 0;
    }

    private static long EnteredTextLength() { lock (TextGate) return _textHas ? (uint)Encoding.UTF8.GetByteCount(_text) + 1 : 0; }

    /// <summary>bool GetEnteredGamepadTextInput(char* text, uint32 cch): the buffer must be exactly the text length + NUL (the legacy rule).</summary>
    private static long EnteredText(IntPtr buf, uint cch)
    {
        lock (TextGate)
        {
            if (!_textHas || buf == IntPtr.Zero) return 0;
            var b = Encoding.UTF8.GetBytes(_text);
            if (cch != b.Length + 1) return 0;
            Marshal.Copy(b, 0, buf, b.Length); Marshal.WriteByte(buf, b.Length, 0);
            return 1;
        }
    }

    /// <summary>void SetOverlayNotificationPosition(ENotificationPosition): 0-3 corners, other values ignored (as the legacy).</summary>
    public static long SetOverlayNotificationPosition(long[] r) { var p = (int)r[1]; if (p >= 0 && p <= 3) OverlayHost.NotificationPosition = p; return 0; }

    /// <summary>void SetOverlayNotificationInset(int nHorizontalInset, int nVerticalInset)</summary>
    public static long SetOverlayNotificationInset(long[] r) { OverlayHost.InsetX = Math.Max(0, (int)r[1]); OverlayHost.InsetY = Math.Max(0, (int)r[2]); return 0; }

    /// <summary>bool GetImageSize(int iImage, uint32* pnWidth, uint32* pnHeight)</summary>
    public static long GetImageSize(long[] r)
    {
        var ok = Images.TryGet((int)r[1], out var w, out var h, out _);
        if (r[2] != 0) Marshal.WriteInt32((IntPtr)r[2], w);
        if (r[3] != 0) Marshal.WriteInt32((IntPtr)r[3], h);
        return ok ? 1 : 0;
    }

    /// <summary>bool GetImageRGBA(int iImage, uint8* pubDest, int nDestBufferSize): fails when the buffer is smaller than w*h*4.</summary>
    public static long GetImageRGBA(long[] r)
    {
        if (!Images.TryGet((int)r[1], out _, out _, out var b) || r[2] == 0 || (int)r[3] < b.Length) return 0;
        Marshal.Copy(b, 0, (IntPtr)r[2], b.Length);
        return 1;
    }
}
