using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamMusic (STEAMMUSIC_INTERFACE_VERSION001), every override of the interface in one place, with a compact player. Follows the legacy steam_api
/// SteamMusic + MusicPlayerManager (tag legacy-steam-api), without its config keys: always enabled, library = the audio files under
/// &lt;data dir&gt;\Music (recursive, sorted; .aac .flac .m4a .mid .midi .mp3 .wav .wma), played through winmm MCI on one lazily started worker thread
/// that also advances to the next track when one ends (polled every 250 ms). The track index and the volume survive in Music\player-state.json.
/// With an empty library the status stays Idle (3) and nothing plays. Status changes post PlaybackStatusHasChanged_t (4001, one byte) and a volume
/// change posts VolumeHasChanged_t (4002, one float). Status values: 1 playing, 2 paused, 3 idle. SetVolume(float) arrives through the float
/// delegate (r[1] = the float bits); GetVolume returns the float bits (the factory converts them to a float return). Client-only. r[0] = this.
/// </summary>
internal static class SteamMusic
{
    private const string Alias = "skynet_steam_music";
    private static readonly string[] Ext = { ".aac", ".flac", ".m4a", ".mid", ".midi", ".mp3", ".wav", ".wma" };
    private static readonly object L = new object();
    private static readonly BlockingCollection<Action> Q = new BlockingCollection<Action>();
    private static List<string> _tracks = new List<string>();   // worker thread only
    private static int _index;                                   // worker thread only
    private static bool _open;                                   // worker thread only
    private static volatile int _status = 3;
    private static float _volume = 1f;
    private static bool _volumeSet;   // the game set the volume itself: the persisted one must not replace it
    private static Thread? _worker;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;
        switch (row.Name)
        {
            case "BIsEnabled": return (o, r) => 1;
            case "BIsPlaying": return (o, r) => _status == 1 || _status == 2 ? 1 : 0;
            case "GetPlaybackStatus": return (o, r) => _status;
            case "Play": return (o, r) => { Run(PlayCore); return 0; };
            case "Pause": return (o, r) => { Run(() => { if (_open && _status == 1 && Mci("pause " + Alias)) SetStatus(2); }); return 0; };
            case "PlayNext": return (o, r) => { Run(() => Change(1)); return 0; };
            case "PlayPrevious": return (o, r) => { Run(() => Change(-1)); return 0; };
            case "SetVolume": return (o, r) => { SetVolume(BitConverter.ToSingle(BitConverter.GetBytes((int)r[1]), 0)); return 0; };
            case "GetVolume": return (o, r) => { lock (L) return BitConverter.ToInt32(BitConverter.GetBytes(_volume), 0); };
        }
        return null;
    }

    private static void SetVolume(float v)
    {
        v = float.IsNaN(v) || float.IsInfinity(v) ? 1f : Math.Max(0f, Math.Min(1f, v));
        bool changed;
        lock (L) { changed = Math.Abs(_volume - v) > 0.0001f; _volume = v; _volumeSet = true; }
        if (!changed) return;
        Hub.Post(4002, BitConverter.GetBytes(v));
        Run(() => { ApplyVolume(); SaveState(); });
    }

    private static void SetStatus(int s)
    {
        if (Interlocked.Exchange(ref _status, s) != s) Hub.Post(4001, new byte[1]);
    }

    // ---- worker ----

    private static void Run(Action a)
    {
        lock (L)
            if (_worker == null) { _worker = new Thread(Loop) { IsBackground = true, Name = "SKYNET Steam Music" }; _worker.Start(); }
        Q.Add(a);
    }

    private static void Loop()
    {
        try
        {
            Refresh(); LoadState();
            while (true)
            {
                if (Q.TryTake(out var a, 250)) { try { a(); } catch (Exception ex) { Log.W("music command failed: " + ex.Message); } }
                if (_open && _status == 1 && Mci("status " + Alias + " mode", out var mode) && mode.Trim() == "stopped") Change(1);   // a finished track advances
            }
        }
        catch (Exception ex) { Log.W("music worker stopped: " + ex.Message); }
    }

    private static void PlayCore()
    {
        if (_tracks.Count == 0) Refresh();
        if (_tracks.Count == 0) { SetStatus(3); return; }
        if (_open && _status == 2) { if (Mci("resume " + Alias)) SetStatus(1); return; }
        if (!_open && !OpenCurrent()) return;
        if (Mci("play " + Alias)) { SetStatus(1); SaveState(); }
    }

    private static void Change(int delta)
    {
        if (_tracks.Count == 0) Refresh();
        if (_tracks.Count == 0) { SetStatus(3); return; }
        var wasActive = _status == 1 || _status == 2;
        if (_open) { Mci("close " + Alias, false); _open = false; }
        _index = Mod(_index + delta, _tracks.Count);
        SetStatus(wasActive && OpenCurrent() && Mci("play " + Alias) ? 1 : 3);
        SaveState();
    }

    private static bool OpenCurrent()
    {
        for (var n = _tracks.Count; n > 0; n--)
        {
            _index = Mod(_index, _tracks.Count);
            if (File.Exists(_tracks[_index]) && Mci("open \"" + _tracks[_index].Replace("\"", "\"\"") + "\" alias " + Alias)) { _open = true; ApplyVolume(); return true; }
            _index++;
        }
        return false;
    }

    private static void ApplyVolume() { if (_open) { float v; lock (L) v = _volume; Mci("setaudio " + Alias + " volume to " + (int)Math.Round(v * 1000f), false); } }

    private static void Refresh()
    {
        try
        {
            Directory.CreateDirectory(N.DataPath("Music"));
            _tracks = Directory.EnumerateFiles(N.DataPath("Music"), "*", SearchOption.AllDirectories).Where(p => Ext.Contains(Path.GetExtension(p).ToLowerInvariant()))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            _index = _tracks.Count == 0 ? 0 : Mod(_index, _tracks.Count);
        }
        catch (Exception ex) { _tracks = new List<string>(); Log.W("music library failed: " + ex.Message); }
    }

    private static void LoadState()
    {
        try
        {
            var p = N.DataPath("Music", "player-state.json");
            if (!File.Exists(p)) return;
            var s = J.Parse(File.ReadAllText(p));
            lock (L) if (!_volumeSet) _volume = Math.Max(0f, Math.Min(1f, J.Get(s, "Volume") is IConvertible v ? Convert.ToSingle(v) : 1f));
            _index = _tracks.Count == 0 ? 0 : Mod(J.I(s, "TrackIndex"), _tracks.Count);
        }
        catch (Exception ex) { Log.W("music state load failed: " + ex.Message); }
    }

    private static void SaveState()
    {
        try { float v; lock (L) v = _volume; Directory.CreateDirectory(N.DataPath("Music")); File.WriteAllText(N.DataPath("Music", "player-state.json"), J.Dump(new Dictionary<string, object> { ["TrackIndex"] = _index, ["Volume"] = v })); }
        catch (Exception ex) { Log.W("music state save failed: " + ex.Message); }
    }

    private static int Mod(int v, int m) { var r = v % m; return r < 0 ? r + m : r; }

    // ---- winmm MCI ----

    private static bool Mci(string cmd, bool log = true)
    {
        var err = mciSendString(cmd, null, 0, IntPtr.Zero);
        if (err != 0 && log) { var m = new StringBuilder(256); Log.W("music: " + cmd + " failed: " + (mciGetErrorString(err, m, m.Capacity) ? m.ToString() : "MCI error " + err)); }
        return err == 0;
    }

    private static bool Mci(string cmd, out string text)
    {
        var sb = new StringBuilder(128);
        var ok = mciSendString(cmd, sb, sb.Capacity, IntPtr.Zero) == 0;
        text = ok ? sb.ToString() : "";
        return ok;
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "mciSendStringW")] private static extern uint mciSendString(string command, StringBuilder? returnValue, int returnLength, IntPtr callback);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "mciGetErrorStringW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool mciGetErrorString(uint error, StringBuilder text, int size);
}
