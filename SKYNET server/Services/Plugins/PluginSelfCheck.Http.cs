using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace SKYNET_server.Services.Plugins;

// Part of `--verify-gc-switch`: the /admin/plugins page through the REAL Razor Pages pipeline (admin gate, antiforgery, handlers), over the
// service graph of the coordinator switch check (its admin "tok-admin", its GC folder with 570 and the sample coordinator 4242).
public static partial class PluginSelfCheck
{
    internal static void RunHttp(
        GcSwitchSelfCheck.Fixture f,
        HttpClient http,
        Func<HttpMethod, string, string?, HttpContent?, string?, string?, HttpRequestMessage> req,
        string? antiforgeryCookie,
        string? antiforgeryToken,
        Action<bool, string> check)
    {
        const uint Sample = 4242;
        long Audit() => f.ScalarLong("SELECT COALESCE(MAX(Id), 0) FROM AdminAudit");
        string Send(HttpMethod method, string url, string? token, HttpContent? content, bool withToken, out HttpStatusCode status, out HttpContentHeaders? headers, out byte[] raw)
        {
            using var response = http.SendAsync(req(method, url, token, content, withToken ? antiforgeryCookie : null, withToken ? antiforgeryToken : null)).GetAwaiter().GetResult();
            status = response.StatusCode;
            headers = response.Content.Headers;
            raw = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            return System.Text.Encoding.UTF8.GetString(raw);
        }

        MultipartFormDataContent Upload(string kind, string fileName, byte[] bytes)
        {
            var content = new MultipartFormDataContent();
            content.Add(new StringContent(kind), "kind");
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            content.Add(file, "zipFile", fileName);
            return content;
        }

        // Who may do what: the gate answers before anything is read.
        Send(HttpMethod.Get, "/admin/plugins?handler=Export&kind=gc&id=4242", null, null, false, out var anonStatus, out _, out _);
        Send(HttpMethod.Get, "/admin/plugins?handler=Export&kind=gc&id=4242", "tok-user", null, false, out var userStatus, out _, out _);
        check(anonStatus == HttpStatusCode.Unauthorized && userStatus == HttpStatusCode.Unauthorized, "plugins http: export is 401 for anonymous and non-admin callers");
        Send(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-user", Upload("gc", "x.zip", new byte[] { 0x50, 0x4B }), true, out var userPost, out _, out _);
        check(userPost == HttpStatusCode.Unauthorized, "plugins http: import by a non-admin is 401");
        var audit0 = Audit();
        Send(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-admin", Upload("gc", "x.zip", new byte[] { 0x50, 0x4B }), false, out var noToken, out _, out _);
        check(noToken == HttpStatusCode.BadRequest && Audit() == audit0, "plugins http: an administrator's import without an antiforgery token is 400 and changes nothing");

        // Export of the sample coordinator.
        Send(HttpMethod.Get, "/admin/plugins?handler=Export&kind=gc&id=4242", "tok-admin", null, false, out var exportStatus, out var exportHeaders, out var exportBytes);
        var names = new List<string>();
        if (exportStatus == HttpStatusCode.OK)
        {
            using var zip = new ZipArchive(new MemoryStream(exportBytes));
            names = zip.Entries.Select(e => e.FullName).ToList();
        }

        check(exportStatus == HttpStatusCode.OK && names.Contains("4242/gc.json") && names.Contains("4242/main.ts") && exportHeaders!.TryGetValues("Content-Disposition", out var disposition) && disposition.Any(d => d.Contains("gc-4242.zip")), "plugins http: an administrator downloads gc-4242.zip with the coordinator in it");
        Send(HttpMethod.Get, "/admin/plugins?handler=Export&kind=gc&id=999999", "tok-admin", null, false, out var missing, out _, out _);
        Send(HttpMethod.Get, "/admin/plugins?handler=Export&kind=nope&id=4242", "tok-admin", null, false, out var badKind, out _, out _);
        check(missing == HttpStatusCode.BadRequest && badKind == HttpStatusCode.BadRequest, "plugins http: export of an unknown plugin or kind is refused");

        // Import: a changed copy of the sample, the coordinator stays enabled; then the rollback.
        var changed = ChangedZip(exportBytes, "4242/main.ts", "// imported over http\nexport async function handle(): Promise<boolean> {\n    return true;\n}\n");
        var before = Audit();
        var body = Send(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-admin", Upload("gc", "plugin.zip", changed), true, out var importStatus, out _, out _);
        var last = f.Audit.Recent(1)[0];
        check(importStatus == HttpStatusCode.OK && body.Contains("\"success\":true", StringComparison.Ordinal) && File.ReadAllText(Path.Combine(f.GcRoot, "4242", "main.ts")).StartsWith("// imported over http") && last.Action == "plugin.import" && last.ActorName == "alice" && Audit() == before + 1 && f.Switch.IsEnabled(Sample),
            $"plugins http: an administrator with a token imports a zip; the audit row names the administrator ({body})");
        var state = Send(HttpMethod.Get, "/admin?handler=GcState", "tok-admin", null, false, out _, out _, out _);
        check(state.Contains("\"previousVersions\":1", StringComparison.Ordinal), "plugins http: the coordinators state tells that a previous version can be restored");
        var rollback = Send(HttpMethod.Post, "/admin/plugins?handler=Rollback", "tok-admin", new FormUrlEncodedContent(new Dictionary<string, string> { ["kind"] = "gc", ["id"] = "4242" }), true, out _, out _, out _);
        check(rollback.Contains("\"success\":true", StringComparison.Ordinal) && !File.ReadAllText(Path.Combine(f.GcRoot, "4242", "main.ts")).StartsWith("// imported over http") && f.Audit.Recent(1)[0].Action == "plugin.rollback", "plugins http: the rollback restores the previous version and is audited");

        // Refusals travel as success=false JSON and leave the folder as it was.
        var tree = Tree(f.GcRoot);
        var auditAfter = Audit();
        var notZip = Send(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-admin", Upload("gc", "plugin.zip", System.Text.Encoding.UTF8.GetBytes("this is not a zip")), true, out _, out _, out _);
        var wrongExt = Send(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-admin", Upload("gc", "plugin.txt", changed), true, out _, out _, out _);
        var hostile = MakeZip(Path.Combine(f.Work, "hostile.zip"), ("../evil.ts", System.Text.Encoding.UTF8.GetBytes("x")));
        var slip = Send(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-admin", Upload("gc", "plugin.zip", File.ReadAllBytes(hostile)), true, out _, out _, out _);
        var noFile = Send(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-admin", new MultipartFormDataContent { { new StringContent("gc"), "kind" } }, true, out _, out _, out _);
        var badKindPost = Send(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-admin", Upload("elsewhere", "plugin.zip", changed), true, out _, out _, out _);
        var noPrevious = Send(HttpMethod.Post, "/admin/plugins?handler=Rollback", "tok-admin", new FormUrlEncodedContent(new Dictionary<string, string> { ["kind"] = "gc", ["id"] = "570" }), true, out _, out _, out _);
        check(new[] { notZip, wrongExt, slip, noFile, badKindPost, noPrevious }.All(b => b.Contains("\"success\":false", StringComparison.Ordinal)) && Tree(f.GcRoot) == tree && Audit() == auditAfter,
            "plugins http: a non-zip, a wrong extension, a zip-slip, a missing file, an unknown kind and a rollback without a previous version are all refused and change nothing");
        // An upload over the cap (streamed, 66 MiB of filler, hard timeout) is answered with the readable message, not a failed request.
        using (var huge = new MultipartFormDataContent { { new StringContent("gc"), "kind" } })
        {
            huge.Add(new StreamContent(new FillerStream(66L * 1024 * 1024)), "zipFile", "huge.zip");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string text;
            try
            {
                using var request = req(HttpMethod.Post, "/admin/plugins?handler=Import", "tok-admin", huge, antiforgeryCookie, antiforgeryToken);
                using var response = http.SendAsync(request, cts.Token).GetAwaiter().GetResult();
                text = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                text = "request failed: " + ex.GetType().Name;
            }

            // A client that is still sending may see the server close the connection instead of reading the answer: both are fine.
            var readable = text.Contains("\"success\":false", StringComparison.Ordinal) && text.Contains("larger than 64 MiB", StringComparison.Ordinal);
            var aborted = text.StartsWith("request failed:", StringComparison.Ordinal);
            var stateAfter = Send(HttpMethod.Get, "/admin?handler=GcState", "tok-admin", null, false, out var stateStatus, out _, out _);
            check((readable || aborted) && Tree(f.GcRoot) == tree && stateStatus == HttpStatusCode.OK && stateAfter.Contains("\"rows\"", StringComparison.Ordinal),
                $"plugins http: an upload over the cap gets the 'larger than 64 MiB' message (or the connection is closed), changes nothing and the server keeps serving ({text})");
        }

        var staging = Path.Combine(f.Work, "plugindata", "Plugins", "staging");
        check(!Directory.Exists(staging) || !Directory.EnumerateFileSystemEntries(staging).Any(), "plugins http: no staging files are left after downloads, imports and refusals");
    }

    /// <summary>A read-only stream of <c>length</c> bytes starting with "PK", produced on the fly (no memory held).</summary>
    private sealed class FillerStream : Stream
    {
        private readonly long _length;
        private long _position;

        public FillerStream(long length) => _length = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, _length - _position);
            for (var i = 0; i < n; i++) buffer[offset + i] = (_position + i) == 0 ? (byte)'P' : (_position + i) == 1 ? (byte)'K' : (byte)0;
            _position += n;
            return n;
        }
    }

    private static byte[] ChangedZip(byte[] original, string entryName, string text)
    {
        using var input = new MemoryStream(original);
        using var output = new MemoryStream();
        using (var source = new ZipArchive(input, ZipArchiveMode.Read))
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            foreach (var entry in source.Entries)
            {
                var copy = target.CreateEntry(entry.FullName);
                using var sink = copy.Open();
                if (entry.FullName == entryName)
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                    sink.Write(bytes, 0, bytes.Length);
                }
                else
                {
                    using var read = entry.Open();
                    read.CopyTo(sink);
                }
            }
        }

        return output.ToArray();
    }
}
