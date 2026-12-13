using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Services.Account;

/// <summary>Durable Aether-only sign-out state and epoch for rejecting auth started before a later sign-out.</summary>
internal static class SignOutMarker
{
    private const string Name = "aether-signed-out";
    private const string Prefix = "SKYNET-AETHER-STATE-1";
    private static readonly object Gate = new();
    private static string PathName => Path.Combine(ConfigStore.RootDir, Name);
    private sealed record State(long Epoch, bool SignedOut);

    public static bool IsSet() { lock (Gate) { using var l = Lock(); return Read().SignedOut; } }
    public static long Epoch() { lock (Gate) { using var l = Lock(); return Read().Epoch; } }
    public static (long Epoch, bool SignedOut) Snapshot() { lock (Gate) { using var l = Lock(); var s = Read(); return (s.Epoch, s.SignedOut); } }

    public static void Set(bool signedOut)
    {
        lock (Gate)
        {
            using var l = Lock();
            var old = Read();
            Write(new State(signedOut ? checked(old.Epoch + 1) : old.Epoch, signedOut));
        }
    }

    /// <summary>Clears the hold only if no sign-out occurred after this auth operation began.</summary>
    public static bool TryClear(long expectedEpoch)
    {
        lock (Gate)
        {
            using var l = Lock();
            var state = Read();
            if (state.Epoch != expectedEpoch) return false;
            Write(state with { SignedOut = false });
            return true;
        }
    }

    private static State Read()
    {
        try
        {
            using var f = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var r = new StreamReader(f);
            var lines = r.ReadToEnd().Split('\n');
            if (lines.Length != 3 || lines[0] != Prefix || !long.TryParse(lines[1], out var epoch) || epoch < 0
                || lines[2] is not ("0" or "1")) throw new InvalidDataException("Invalid Aether sign-out marker.");
            return new State(epoch, lines[2] == "1");
        }
        catch (FileNotFoundException) { return new State(0, false); }
        catch (DirectoryNotFoundException) { return new State(0, false); }
    }

    private static void Write(State state)
    {
        Directory.CreateDirectory(ConfigStore.RootDir);
        var tmp = PathName + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new StreamWriter(f)) { w.Write($"{Prefix}\n{state.Epoch}\n{(state.SignedOut ? "1" : "0")}"); w.Flush(); f.Flush(true); }
        if (File.Exists(PathName)) File.Replace(tmp, PathName, null);
        else File.Move(tmp, PathName);
    }

    private static FileStream Lock()
    {
        Directory.CreateDirectory(ConfigStore.RootDir);
        var until = DateTime.UtcNow.AddSeconds(3);
        while (true)
        {
            try { return new FileStream(PathName + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(25); }
        }
    }
}
