using System.Diagnostics.Eventing.Reader;

namespace SKYNET.Client.Diag;

/// <summary>One query of the Windows Application log at exit (Event ID 1000 application error, 1001 Windows Error Reporting) for the game's exe. Any failure is ignored.</summary>
internal static class DiagEventLog
{
    public static List<string> Lookup(string exeFileName, int lastSeconds = 120, int timeoutMs = 1500)
    {
        var r = new List<string>();
        try
        {
            var t = Task.Run(() =>
            {
                var list = new List<string>();
                var q = new EventLogQuery("Application", PathType.LogName, "*[System[(EventID=1000 or EventID=1001) and TimeCreated[timediff(@SystemTime) <= " + lastSeconds * 1000 + "]]]") { ReverseDirection = true };
                using var rd = new EventLogReader(q);
                for (EventRecord? e = rd.ReadEvent(); e != null && list.Count < 2; e = rd.ReadEvent())
                {
                    using (e)
                    {
                        string text; try { text = e.FormatDescription() ?? ""; } catch { continue; }
                        if (text.IndexOf(exeFileName, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        var first = text.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).Take(3);
                        list.Add("Application log " + e.Id + ": " + string.Join(" | ", first));
                    }
                }
                return list;
            });
            if (t.Wait(timeoutMs)) r = t.Result;
        }
        catch { }
        return r;
    }
}
