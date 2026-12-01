using SKYNET.Capture;

namespace SKYNET.Hook.Check;

/// <summary>
/// selftest uploader: CaptureUploader against a fake ingest endpoint. Nothing may be lost or reordered: the server being down at first (nothing listening), then answering 503
/// twice, then accepting; 2000 small records are batched under 4 MiB per request, and one record larger than 4 MiB is sent alone.
/// </summary>
internal static class CaptureUploaderChecks
{
    private static int _bad;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine("selftest uploader: " + name + (ok ? " ok" : " FAIL" + (detail.Length > 0 ? " (" + detail + ")" : "")));
        if (!ok) _bad++;
    }

    public static int Run()
    {
        _bad = 0;
        try
        {
            using var ingest = new FakeIngest();
            var key = "up/x";
            var up = new CaptureUploader(ingest.Url("up", "x"));
            var big = "{\"big\":\"" + new string('a', 5 * 1024 * 1024) + "\"}";
            for (var i = 0; i < 1000; i++) up.Enqueue("{\"i\":" + i + "}");
            up.Enqueue(big);
            for (var i = 1000; i < 2000; i++) up.Enqueue("{\"i\":" + i + "}");
            Thread.Sleep(3500);   // a refused connect on Windows takes about a second
            Check("server down: nothing acknowledged, nothing dropped, retrying", up.Acked == 0 && up.Enqueued == 2001 && up.Failures > 0, "acked " + up.Acked + ", failures " + up.Failures);
            ingest.FailNext = 2;
            ingest.Start();
            Check("everything delivered once the server answers", up.Flush(20000), "acked " + up.Acked + " of " + up.Enqueued + ", last error " + up.LastError);
            var lines = ingest.Lines(key);
            Check("2001 records, in order, each once", lines.Length == 2001 && lines[0] == "{\"i\":0}" && lines[1000] == big && lines[2000] == "{\"i\":1999}" && Enumerable.Range(0, 1000).All(i => lines[i] == "{\"i\":" + i + "}") && Enumerable.Range(1000, 1000).All(i => lines[i + 1] == "{\"i\":" + i + "}"));
            int[] sizes; lock (ingest.RequestSizes) sizes = ingest.RequestSizes.ToArray();
            Check("batches stay under 4 MiB, the larger record travels alone", sizes.Count(n => n > 4 * 1024 * 1024) == 1 && sizes.Max() == big.Length + 1, string.Join(",", sizes));
            Check("the 503 answers were not taken as delivered", up.Failures >= 3, "failures " + up.Failures);
        }
        catch (Exception ex) { _bad++; Console.WriteLine("selftest uploader: " + ex); }
        return _bad;
    }
}
