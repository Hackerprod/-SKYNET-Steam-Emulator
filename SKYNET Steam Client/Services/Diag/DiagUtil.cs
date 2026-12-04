namespace SKYNET.Client.Diag;

internal static class DiagUtil
{
    /// <summary>The last <paramref name="n"/> items (net472 has no Enumerable.TakeLast).</summary>
    public static List<T> Tail<T>(IEnumerable<T> items, int n)
    {
        var l = items as IList<T> ?? items.ToList();
        var skip = Math.Max(0, l.Count - n);
        var r = new List<T>(Math.Min(n, l.Count));
        for (var i = skip; i < l.Count; i++) r.Add(l[i]);
        return r;
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";
}
