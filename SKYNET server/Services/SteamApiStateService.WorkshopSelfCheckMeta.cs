using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

// Metadata of hosted items: the details parser against the two REAL recorded answers, hostile answers, the text sanitiser,
// bounded reads, the image header parser, the acf reader, preview storage, and how an import treats existing text and preview.
// No test here talks to Steam: the stub handler serves the recorded files in Assets\WorkshopFixtures.
public sealed partial class SteamApiStateService
{
    private static byte[] MakePng(int width, int height, int total = 40, string chunk = "IHDR", int chunkLength = 13)
    {
        var bytes = new byte[Math.Max(total, 24)];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        void Put32(int at, long v) { bytes[at] = (byte)(v >> 24); bytes[at + 1] = (byte)(v >> 16); bytes[at + 2] = (byte)(v >> 8); bytes[at + 3] = (byte)v; }
        Put32(8, chunkLength);
        Encoding.ASCII.GetBytes(chunk).CopyTo(bytes, 12);
        Put32(16, width);
        Put32(20, height);
        return bytes;
    }

    private static byte[] JpegSof(byte marker, int width, int height) => new byte[]
    {
        0xFF, marker, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01
    };

    private static byte[] JpegSegment(byte marker, int dataLength) =>
        new byte[] { 0xFF, marker, (byte)((dataLength + 2) >> 8), (byte)(dataLength + 2) }.Concat(new byte[dataLength]).ToArray();

    private static byte[] JpegFrom(params byte[][] segments) =>
        new byte[] { 0xFF, 0xD8 }.Concat(segments.SelectMany(s => s)).ToArray();

    private static byte[] MakeJpeg(int width, int height, int total = 80)
    {
        var core = JpegFrom(JpegSegment(0xE0, 14), JpegSof(0xC0, width, height));
        return core.Concat(new byte[Math.Max(0, total - core.Length)]).ToArray();
    }

    // A readable stream that never ends and counts what was taken from it (proves a read is cut off, not buffered).
    private sealed class EndlessStream : Stream
    {
        private readonly byte[] _head;
        public long Served;
        public EndlessStream(byte[] head) => _head = head;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Served; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var at = Served + i;
                buffer[offset + i] = at < _head.Length ? _head[at] : (byte)0x41;
            }

            Served += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Json(string body, bool asBytes = false) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Raw(byte[] body, string type) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue(type) } } };

    private static string DetailsJson(string fields) =>
        "{\"response\":{\"result\":1,\"resultcount\":1,\"publishedfiledetails\":[{\"publishedfileid\":\"4100001\",\"result\":1,\"consumer_app_id\":570," + fields + "}]}}";

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Assets", "WorkshopFixtures", name);

    private static void RunMetadataClientChecks(Action<bool, string> check)
    {
        var stub = new StubHandler();
        var client = new WorkshopMetadataClient(stub);
        WorkshopDetailsResult Details(ulong id = 4100001) => client.FetchDetailsAsync(id).GetAwaiter().GetResult();
        WorkshopPreviewResult Preview(long cap = 2 * 1024 * 1024) => client.FetchPreviewAsync("https://images.steamusercontent.com/ugc/1/", cap).GetAwaiter().GetResult();

        // ---- the two REAL recorded answers ------------------------------------------------------------
        var real1 = File.ReadAllText(FixturePath("rs_3246316298.json"));
        var real2 = File.ReadAllText(FixturePath("rs_855965029.json"));
        string? posted = null;
        stub.Respond = r => { posted = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult(); return Json(real1); };
        var d1 = Details(3246316298UL).Details;
        check(d1 != null && d1.Title == "Open Hyper AI [7.41]" && d1.TimeUpdated == 1776469765 && d1.TimeCreated == 1715672283 && d1.FileSize == 3879555 && d1.Subscriptions == 594633 &&
              d1.Favorited == 1046 && d1.Views == 68100 && d1.Tags == "Bot Script" && d1.CreatorSteamId == 76561198113427529UL && d1.PreviewUrl.StartsWith("https://images.steamusercontent.com/ugc/", StringComparison.Ordinal) && !d1.Banned,
            "metadata: the real answer for 3246316298 (consumer_app_id) parses: title, dates, file size string, counters, tag, creator, preview");
        check(d1 != null && d1.Description.StartsWith("ALL 127 heroes supported.", StringComparison.Ordinal) && !d1.Description.Contains("[h1]") && !d1.Description.Contains("[b]") && Encoding.UTF8.GetByteCount(d1.Description) <= WorkshopMetaText.DescriptionBytes,
            "metadata: the BBCode of the real description is stripped and the text fits the game's buffer");
        check(posted != null && posted.Contains("publishedfileids%5B0%5D=3246316298") && posted.Contains("itemcount=1"), "metadata: the request asks for the Steam id (the alias is never sent)");
        stub.Respond = _ => Json(real2);
        var d2 = Details(855965029UL).Details;
        check(d2 != null && d2.Title == "Ranked Matchmaking AI" && d2.TimeUpdated == 1702389256 && d2.FileSize == 11020603 && d2.Subscriptions == 3724255 && d2.Description.StartsWith("This project is an improved Dota2 Bot script", StringComparison.Ordinal) && !d2.Description.Contains('\r'),
            "metadata: the real answer for 855965029 parses (CRLF in the description becomes LF)");
        stub.Respond = _ => Json(File.ReadAllText(FixturePath("rs_1627071163.json")));
        var d3 = Details(1627071163UL).Details;
        check(d3 != null && d3.Title == "天地星AI · 固定搭配" && d3.Subscriptions == 607247 && d3.FileSize == 2226915 && Encoding.UTF8.GetByteCount(d3.Title) <= 128 && !d3.Banned,
            "metadata: the recorded answer for 1627071163 (CJK title) parses");
        stub.Respond = _ => Json(File.ReadAllText(FixturePath("rs_837040016.json")));
        var d4 = Details(837040016UL).Details;
        check(d4 != null && d4.Title == "BOT EXPERIMENT Credit:FURIOUSPUPPY" && d4.TimeUpdated == 1618153242 && d4.Subscriptions == 1152810 && !d4.Description.Contains("[b]"),
            "metadata: the recorded answer for 837040016 parses and its BBCode is stripped");
        stub.Respond = _ => Json(real1.Replace("\"consumer_app_id\":570", "\"consumer_appid\":570"));
        check(Details(3246316298UL).Details?.Title == "Open Hyper AI [7.41]", "metadata: the old spelling consumer_appid is still accepted");
        stub.Respond = _ => Json(real1.Replace("\"consumer_app_id\":570", "\"consumer_app_id\":440"));
        var other = Details(3246316298UL);
        check(other.Details == null && other.Reason == "not a Dota 2 item", "metadata: an item of another app (consumer_app_id 440) is refused with that reason");
        stub.Respond = _ => Json(real1.Replace("\"result\":1,\"creator\"", "\"result\":9,\"creator\""));
        check(Details(3246316298UL).Details == null, "metadata: result 9 is refused");
        stub.Respond = _ => Json(real1);
        check(Details(1111).Details == null, "metadata: an answer for a different id than asked is refused");

        // ---- failures say why ---------------------------------------------------------------------------
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.Found);
        check(Details().Details == null && Details().Reason.Contains("302"), "metadata: a redirect is a failure (not followed) and says so");
        stub.Respond = _ => new HttpResponseMessage((HttpStatusCode)429);
        check(Details().Reason == "Steam answered HTTP 429", "metadata: HTTP 429 is named");
        stub.Respond = _ => throw new HttpRequestException("boom");
        check(Details().Details == null && Details().Reason == "no network", "metadata: a network failure says 'no network'");
        stub.Respond = _ => Json("not json");
        check(Details().Details == null && Details().Reason.Contains("could not be read"), "metadata: garbage is reported, not thrown");
        stub.Respond = _ => Json("""{"response":{"publishedfiledetails":[]}}""");
        check(Details().Details == null, "metadata: an empty list is a failure");

        // ---- hostile text -------------------------------------------------------------------------------
        stub.Respond = _ => Json(DetailsJson("\"title\":\"" + new string('x', 400 * 1024) + "\",\"description\":\"d\""));
        var huge = Details().Details;
        check(huge != null && Encoding.UTF8.GetByteCount(huge.Title) == 128, "hostile: a 400 KB title is cut to 128 bytes");
        stub.Respond = _ => Json(DetailsJson("\"title\":\"" + new string('x', 1024 * 1024) + "\""));
        check(Details().Details == null, "hostile: a 1 MB answer is refused by the body cap");
        var cjk = string.Concat(Enumerable.Repeat("\u3042", 500));
        var cjkLong = string.Concat(Enumerable.Repeat("\u3042", 5000));
        stub.Respond = _ => Json(DetailsJson("\"title\":\"" + cjk + "\",\"description\":\"" + cjkLong + "\""));
        var cjkDetails = Details().Details;
        check(cjkDetails != null && Encoding.UTF8.GetByteCount(cjkDetails.Title) == 126 && cjkDetails.Title.All(c => c == '\u3042') && Encoding.UTF8.GetByteCount(cjkDetails.Description) == 7998,
            "hostile: the 128-byte title budget holds 42 CJK characters and never splits one; the description likewise (7999 bytes)");
        stub.Respond = _ => Json(DetailsJson("\"title\":\"<script>alert(1)</script>\\u202Ea\\u2066b\\u200Bc\\uFEFFd\\u0007e\\u2028f\",\"description\":\"<img src=x onerror=alert(1)>\""));
        var script = Details().Details;
        check(script != null && script.Title == "<script>alert(1)</script>abcdef" && script.Description == "<img src=x onerror=alert(1)>", "hostile: HTML stays plain text (the pages encode it); control, bidi and format characters are removed");
        check(WorkshopMetaText.Sanitize("a\u061Cb\u200Ec\u202Bd", 100, false) == "abcd", "sanitiser: the Arabic letter mark U+061C and the other bidi format characters are removed");
        var invalid = Encoding.UTF8.GetBytes(DetailsJson("\"title\":\"AXB\",\"description\":\"ok\"")).ToList();
        invalid[invalid.IndexOf((byte)'X')] = 0xFF;
        stub.Respond = _ => Raw(invalid.ToArray(), "application/json");
        var bad8 = Details().Details;
        check(bad8 != null && bad8.Title == "A\uFFFDB" && bad8.Description == "ok", "hostile: invalid UTF-8 in the body becomes U+FFFD in that field only");
        stub.Respond = _ => Json(DetailsJson("\"title\":\"A\\ud800B\",\"description\":\"x\\udc00y \\ud83d\\ude00\",\"time_updated\":1700000000"));
        var lone = Details().Details;
        check(lone != null && lone.Title == "A\uFFFDB" && lone.Description == "x\uFFFDy \U0001F600" && lone.TimeUpdated == 1700000000, "hostile: an escaped lone surrogate is U+FFFD in its own field, a valid pair stays, the other fields still parse");
        stub.Respond = _ => Json(DetailsJson("\"title\":123,\"description\":[1],\"time_updated\":\"abc\",\"file_size\":-5,\"tags\":\"x\",\"subscriptions\":1.5e3,\"views\":99999999999999,\"favorited\":-4"));
        var wrong = Details().Details;
        check(wrong != null && wrong.Title == "" && wrong.Description == "" && wrong.TimeUpdated == 0 && wrong.FileSize == 0 && wrong.Tags == "" && wrong.Subscriptions == 0 && wrong.Views == uint.MaxValue && wrong.Favorited == 0,
            "hostile: wrong JSON types, negative, float and huge numbers give empty/zero/clamped values instead of failing");
        var manyTags = string.Join(",", Enumerable.Range(0, 1500).Select(i => "{\"tag\":\"" + i + new string('t', 200) + "\"}"));
        stub.Respond = _ => Json(DetailsJson("\"title\":\"t\",\"tags\":[" + manyTags + "]"));
        var tagged = Details().Details;
        check(tagged != null && tagged.Tags.Split(',').Length == 8 && tagged.Tags.Split(',').All(t => t.Length == 64) && Encoding.UTF8.GetByteCount(tagged.Tags) <= 1024, "hostile: 1500 long tags become 8 tags of 64 characters");
        stub.Respond = _ => Json(DetailsJson("\"title\":\"t\",\"tags\":[{\"tag\":\"Bot Script\"},{\"tag\":\"a,b\"},{\"tag\":\"bot script\"},{\"tag\":\"\\u0007x\"},{\"tag\":5}]"));
        check(Details().Details?.Tags == "Bot Script,ab,x", "hostile: tags lose commas and control characters and are de-duplicated");

        // ---- text sanitiser -------------------------------------------------------------------------------
        check(WorkshopMetaText.Sanitize("[b][i]x[/b] [url=https://a.b/c]link[/url] [img]http://x/y.png[/img][*]one[list]\r\n\r\n\r\n\r\n\r\ntail[url=https://u]open", 7999, true, true) == "x link (https://a.b/c) - one\n\n\ntail" + "open",
            "sanitiser: nested and unclosed BBCode is stripped, links keep their address, [img] is dropped, long blank runs collapse");
        check(WorkshopMetaText.Sanitize("[url=javascript:alert(1)]x[/url]", 100, false, true) == "x", "sanitiser: a link that is not http(s) keeps only its text");
        check(WorkshopMetaText.Sanitize("a\0b\u007Fc\u0085d", 100, true) == "abcd" && WorkshopMetaText.Sanitize("a\nb\tc", 100, false) == "abc", "sanitiser: NUL, DEL and C1 characters go; a single line has no line break");
        var emoji100 = string.Concat(Enumerable.Repeat("\U0001F600", 100));
        check(Encoding.UTF8.GetByteCount(WorkshopMetaText.Sanitize(emoji100, 128, false)) == 128 && WorkshopMetaText.Sanitize(emoji100, 130, false).Length == 64, "sanitiser: the cut is by UTF-8 bytes on a code-point boundary (4-byte characters)");
        check(WorkshopMetaText.IsPlaceholderTitle("Workshop item 123") && !WorkshopMetaText.IsPlaceholderTitle("Workshop item 12x") && !WorkshopMetaText.IsPlaceholderTitle("Workshop item ") && !WorkshopMetaText.IsPlaceholderTitle("My Workshop item 1"), "sanitiser: only 'Workshop item <digits>' is a placeholder");
        check(WorkshopMetaText.NormalizeForCompare("a\r\nb \r\n") == WorkshopMetaText.NormalizeForCompare("a\nb"), "sanitiser: CRLF and trailing blanks do not count as an edit");

        // ---- bounded reads ----------------------------------------------------------------------------------
        stub.Respond = _ => Raw(new byte[600 * 1024], "application/json");
        check(Details().Details == null && Details().Reason.Contains("larger"), "body cap: a details answer above 512 KB with a Content-Length is refused");
        var endless = new EndlessStream(Encoding.UTF8.GetBytes("{\"response\":"));
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(endless) };
        var chunkedResult = Details();
        check(chunkedResult.Details == null && endless.Served < WorkshopMetadataClient.MaxDetailsBytes + 64 * 1024 && endless.Served > 0, $"body cap: a chunked answer without Content-Length is cut off at the cap ({endless.Served} bytes taken from an endless stream)");
        var endlessImage = new EndlessStream(MakePng(16, 16));
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(endlessImage) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
        var chunkedPreview = Preview();
        check(chunkedPreview.Bytes == null && chunkedPreview.Reason.Contains("cap") && endlessImage.Served < 2 * 1024 * 1024 + 64 * 1024, $"body cap: a chunked preview without Content-Length is cut off at 2 MB ({endlessImage.Served} bytes)");
        stub.Respond = _ => Raw(new byte[3 * 1024 * 1024], "image/png");
        check(Preview().Bytes == null && Preview().Reason.Contains("2 MB cap"), "body cap: a 3 MB preview with a Content-Length is refused and the message names the cap");
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(600)))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream()) };
            var timed = client.FetchDetailsAsync(4100001, cancel.Token).GetAwaiter().GetResult();
            check(timed.Details == null && watch.Elapsed < TimeSpan.FromSeconds(8), $"timeout: a body that stops answering is abandoned when the token fires ({watch.ElapsedMilliseconds} ms)");
        }

        // ---- previews ---------------------------------------------------------------------------------------
        var requestsBefore = stub.Requests.Count;
        check(client.GetPreviewAsync("https://evil.com/x.png", 1 << 20).GetAwaiter().GetResult() == null && stub.Requests.Count == requestsBefore, "preview: a host outside the allowlist is never contacted");
        stub.Respond = _ => Raw(MakePng(32, 32), "image/png");
        var okPng = Preview();
        check(okPng.Bytes != null && okPng.Extension == "png" && okPng.Reason == "", "preview: a png with png content type and a good header is accepted");
        stub.Respond = _ => Raw(MakePng(32, 32), "image/jpeg");
        check(Preview().Bytes == null, "preview: a content type that disagrees with the bytes is refused");
        stub.Respond = _ => Raw(MakeJpeg(640, 360), "image/jpeg");
        check(Preview().Extension == "jpg", "preview: a jpeg is accepted");
        stub.Respond = _ => Raw(Encoding.ASCII.GetBytes("<html><script>alert(1)</script></html>"), "text/html");
        check(Preview().Bytes == null && Preview().Reason.Contains("not a png or jpeg"), "preview: a non-image type is refused");
        stub.Respond = _ => Raw(Encoding.ASCII.GetBytes("<html><script>alert(1)</script></html>"), "image/png");
        check(Preview().Bytes == null && Preview().Reason.Contains("neither png nor jpeg"), "preview: an image content type with an HTML body is refused");
        stub.Respond = _ => Raw(Encoding.ASCII.GetBytes("GIF89a\x01\0\x01\0"), "image/gif");
        check(Preview().Bytes == null && Preview().Reason == "preview skipped: the image is GIF, only png/jpeg are kept", "preview: GIF is skipped with a clear message");
        stub.Respond = _ => Raw(Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBPVP8 "), "image/webp");
        check(Preview().Bytes == null && Preview().Reason.Contains("WEBP"), "preview: WebP is skipped with a clear message");
        stub.Respond = _ => Raw(Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBPVP8 "), "image/png");
        check(Preview().Bytes == null, "preview: WebP bytes under a png content type are refused");
        foreach (var code in new[] { HttpStatusCode.MovedPermanently, HttpStatusCode.Found })
        {
            stub.Respond = _ => { var redirect = new HttpResponseMessage(code); redirect.Headers.Location = new Uri("http://127.0.0.1/x"); return redirect; };
            check(Preview().Bytes == null && stub.Requests.Count(r => r.RequestUri!.Host == "127.0.0.1") == 0, $"preview: a {(int)code} to a loopback address is not followed");
        }

        stub.Respond = _ => { var redirect = new HttpResponseMessage(HttpStatusCode.Found); redirect.Headers.Location = new Uri("https://169.254.169.254/latest"); return redirect; };
        check(Preview().Bytes == null && stub.Requests.All(r => r.RequestUri!.Host != "169.254.169.254"), "preview: a redirect to the metadata address is not followed");

        // ---- image header parser ---------------------------------------------------------------------------
        string? Reject(byte[] data) => WorkshopImageHeader.Reject(data, out _);
        check(Reject(MakePng(4000, 4000)) == null && Reject(MakePng(4096, 4096)) != null && Reject(MakePng(5000, 5000)) != null && Reject(MakePng(4097, 16)) != null && Reject(MakePng(4096, 3906)) == null && Reject(MakePng(4096, 3907)) != null,
            "image: png 4000x4000 is accepted; 4096x4096 (16.7 MP), 5000x5000 and a side over 4096 are refused; the 16 MP line is exact");
        check(Reject(MakePng(0, 5)) != null && Reject(MakePng(5, 0)) != null && Reject(MakePng(16, 16, 40, "tEXt")) != null && Reject(MakePng(16, 16, 40, "IHDR", 12)) != null && Reject(MakePng(16, 16).Take(20).ToArray()) != null,
            "image: png with a zero side, a first chunk that is not IHDR, an IHDR of the wrong length, or a cut header is refused");
        check(Reject(JpegFrom(JpegSof(0xC0, 65535, 65535))) != null && Reject(JpegFrom(JpegSof(0xC0, 4000, 4000))) == null && Reject(JpegFrom(JpegSof(0xC2, 800, 600))) == null,
            "image: jpeg 65535x65535 is refused, 4000x4000 baseline and a progressive frame (SOF2) are accepted");
        var skipped = WorkshopImageHeader.Read(JpegFrom(JpegSegment(0xE0, 14), JpegSegment(0xC4, 20), JpegSof(0xC8, 99, 99), JpegSof(0xCC, 98, 98), JpegSof(0xC0, 10, 12)));
        check(skipped is { Type: "jpg", Width: 10, Height: 12 }, "image: jpeg segments DHT (C4), JPG (C8) and DAC (CC) are not frame headers; the real SOF after them is read");
        check(Reject(JpegFrom(JpegSegment(0xE0, 14))) != null && Reject(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0, 0 }) != null && Reject(JpegFrom(new byte[] { 0xFF, 0xE1, 0xFF, 0xFF, 1, 2, 3 })) != null && Reject(JpegFrom(new byte[] { 0xFF, 0xDA, 0x00, 0x08, 0, 0, 0, 0, 0, 0 })) != null,
            "image: a jpeg without a frame header, cut before it, with a lying segment length, or that starts scanning first is refused");
        var manySegments = JpegFrom(Enumerable.Range(0, 70).Select(_ => JpegSegment(0xE1, 2)).Append(JpegSof(0xC0, 10, 10)).ToArray());
        check(Reject(manySegments) != null && Reject(JpegFrom(Enumerable.Range(0, 20).Select(_ => JpegSegment(0xE1, 2)).Append(JpegSof(0xC0, 10, 10)).ToArray())) == null, "image: the jpeg marker walk is bounded to 64 segments");
        check(WorkshopImageHeader.Read(Encoding.ASCII.GetBytes("GIF89a......"))?.Type == "gif" && Reject(Array.Empty<byte>()) != null && Reject(new byte[] { 1, 2, 3 }) != null, "image: GIF is named, empty and unknown bytes are refused");

        // ---- acf reader ---------------------------------------------------------------------------------------
        const string acf = "\"AppWorkshop\"\n{\n\t\"appid\"\t\t\"570\"\n\t\"SizeOnDisk\"\t\t\"3879555\"\n\t\"WorkshopItemsInstalled\"\n\t{\n\t\t\"3246316298\"\n\t\t{\n\t\t\t\"size\"\t\t\"3879555\"\n\t\t\t\"timeupdated\"\t\t\"1776469765\"\n\t\t\t\"manifest\"\t\t\"1\"\n\t\t}\n\t}\n\t\"WorkshopItemDetails\"\n\t{\n\t\t\"3246316298\"\n\t\t{\n\t\t\t\"timeupdated\"\t\t\"5\"\n\t\t}\n\t}\n}\n";
        check(WorkshopAcf.TryParseTimeUpdated(acf, 3246316298UL, out var acfTime) && acfTime == 1776469765 && !WorkshopAcf.TryParseTimeUpdated(acf, 1, out _), "acf: timeupdated is read from WorkshopItemsInstalled for the asked id only");
        check(!WorkshopAcf.TryParseTimeUpdated("\"AppWorkshop\" { \"WorkshopItemsInstalled\" {", 3246316298UL, out _) && !WorkshopAcf.TryParseTimeUpdated("not vdf at all", 1, out _) && !WorkshopAcf.TryParseTimeUpdated("\"a\" \"b\" }", 1, out _) && !WorkshopAcf.TryParseTimeUpdated(new string('{', 100), 1, out _) && !WorkshopAcf.TryParseTimeUpdated("", 1, out _),
            "acf: a missing block, truncated or malformed text, runaway nesting and an empty file give no value");
        var acfFile = Path.Combine(Path.GetTempPath(), "skynet-acf-" + Guid.NewGuid().ToString("N")[..8] + ".acf");
        try
        {
            File.WriteAllText(acfFile, acf + new string(' ', 1100 * 1024));
            check(!WorkshopAcf.TryReadTimeUpdated(acfFile, 3246316298UL, out _) && !WorkshopAcf.TryReadTimeUpdated(acfFile + ".missing", 3246316298UL, out _), "acf: a file over 1 MB and a missing file are ignored");
            File.WriteAllText(acfFile, acf);
            check(WorkshopAcf.TryReadTimeUpdated(acfFile, 3246316298UL, out var fromFile) && fromFile == 1776469765, "acf: a normal file is read");
        }
        finally
        {
            try { File.Delete(acfFile); } catch { /* best effort */ }
        }
    }

    // A body that gives one byte and then waits until the request is cancelled.
    private sealed class SlowStream : Stream
    {
        private int _gave;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_gave++ == 0)
            {
                buffer.Span[0] = (byte)'{';
                return 1;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Import and fetch behaviour on real rows: existing text survives, the preview survives a re-import, the acf date is used,
    // and a fetch with the recorded Steam answers fills the item.
    private static void RunWorkshopMetadataChecks(IDbContextFactory<SteamDbContext> factory, WorkshopStorage storage, Func<ulong> owner, string work, Action<bool, string> check)
    {
        var import = new WorkshopImportService(factory, storage, owner);
        var folder = Path.Combine(work, "meta-fixture");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "hero_selection.lua"), "function Think() end");

        // storage: the preview is written to a temp name and moved; a missing revision folder fails without creating anything.
        var first = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 4_300_001, Title = "Steam Title", Description = "Steam text", TimeUpdated = 1_700_000_000, Preview = MakePng(32, 32, 64), Tags = "Bot Script" });
        var row = GetRow(factory, 4_300_001);
        check(first.Success && row.Title == "Steam Title" && row.Description == "Steam text" && row.PreviewFile == "preview.png" && row.TimeUpdated == 1_700_000_000 && row.FileSize == first.Package!.PackageSize,
            "import: Steam text, preview and update date are stored; the package size stays the package's own");

        // A re-import with different text and no preview: the edited-looking title and description stay, the preview moves to the new revision.
        var second = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 4_300_001, Title = "Another", Description = "Another text" });
        row = GetRow(factory, 4_300_001);
        var r2 = storage.RevisionDirectory(570, 4_300_001, 2);
        check(second.Success && second.Revision == 2 && row.Title == "Steam Title" && row.Description == "Steam text", "re-import: an existing title and description are not overwritten");
        check(row.PreviewFile == "preview.png" && File.Exists(Path.Combine(r2, "preview.png")) && new FileInfo(Path.Combine(r2, "preview.png")).Length == 64 && !Directory.Exists(storage.RevisionDirectory(570, 4_300_001, 1)),
            "re-import: without a new preview the old one is carried into the new revision (and the old revision folder is gone)");
        var third = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 4_300_001, Preview = MakeJpeg(64, 64, 100) });
        row = GetRow(factory, 4_300_001);
        check(third.Success && row.PreviewFile == "preview.jpg" && File.Exists(Path.Combine(storage.RevisionDirectory(570, 4_300_001, 3), "preview.jpg")) && !File.Exists(Path.Combine(storage.RevisionDirectory(570, 4_300_001, 3), "preview.png")), "re-import: a new preview replaces the old one (different type)");
        var bad = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 4_300_001, Preview = MakePng(5000, 5000) });
        check(!bad.Success && bad.Message.Contains("too large") && GetRow(factory, 4_300_001).Revision == 3, "re-import: a preview over the pixel budget refuses the import and changes nothing");

        // Placeholder rows are filled; a placeholder keeps the Steam id of an aliased item.
        var alias = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 3_999_888_777UL });
        var aliasRow = GetRow(factory, alias.PublishedFileId);
        check(alias.Success && alias.SourceId == 3_999_888_777UL && aliasRow.Title == "Workshop item 3999888777" && aliasRow.Description == "", "import: without a title the row gets the placeholder naming the Steam id");
        var filled = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 3_999_888_777UL, Title = "Open Hyper AI [7.41]", Description = "from steam" });
        aliasRow = GetRow(factory, alias.PublishedFileId);
        check(filled.Success && aliasRow.Title == "Open Hyper AI [7.41]" && aliasRow.Description == "from steam", "re-import: a placeholder title and an empty description are filled");
        SetHostedRow(factory, alias.PublishedFileId, r => { r.Title = "My own name"; r.Description = "my words"; r.MetaLocks = 3; });
        import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 3_999_888_777UL, Title = "Open Hyper AI [7.41]", Description = "from steam again" });
        aliasRow = GetRow(factory, alias.PublishedFileId);
        check(aliasRow.Title == "My own name" && aliasRow.Description == "my words", "re-import: a title and description the admin edited are kept");

        // Preview storage.
        var dir = storage.RevisionDirectory(570, 4_300_001, 3);
        var name = storage.WritePreview(570, 4_300_001, 3, MakePng(8, 8, 50), "png");
        check(name == "preview.png" && File.Exists(Path.Combine(dir, "preview.png")) && !File.Exists(Path.Combine(dir, "preview.jpg")) && !Directory.GetFiles(dir, "*.tmp").Any(), "storage: WritePreview replaces the preview, removes the other type and leaves no temp file");
        var failDir = storage.RevisionDirectory(570, 4_300_001, 3);
        File.Delete(Path.Combine(failDir, "preview.png"));
        Directory.CreateDirectory(Path.Combine(failDir, "preview.jpg")); // a directory where the file must go: the move cannot succeed
        var crashed = false;
        try { storage.WritePreview(570, 4_300_001, 3, MakeJpeg(8, 8), "jpg"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { crashed = true; }
        check(crashed && !Directory.GetFiles(failDir, "*.tmp").Any() && GetRow(factory, 4_300_001).PreviewFile == "preview.jpg", "storage: a write that fails halfway leaves no temp file and does not touch the row");
        Directory.Delete(Path.Combine(failDir, "preview.jpg"));
        var missingRevision = false;
        try { storage.WritePreview(570, 4_300_001, 99, MakePng(8, 8), "png"); } catch (WorkshopImportException) { missingRevision = true; }
        check(missingRevision && !Directory.Exists(storage.RevisionDirectory(570, 4_300_001, 99)), "storage: a missing revision folder fails cleanly and is not created");

        // Fetch with the recorded answers through the admin service (steamcmd is a fake runner).
        var real1 = File.ReadAllText(FixturePath("rs_3246316298.json"));
        var real2 = File.ReadAllText(FixturePath("rs_855965029.json"));
        var steam = new StubHandler();
        steam.Respond = request => request.Method == HttpMethod.Post
            ? Json(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("3246316298") ? real1 : real2)
            : Raw(MakeJpeg(1024, 768, 2000), "image/jpeg");
        var runner = new FakeRunner();
        var options = new SteamCmdOptions { ExePath = Environment.ProcessPath ?? "C:\\Windows\\System32\\cmd.exe", Timeout = TimeSpan.FromSeconds(30), MaxJobBytes = 1024 * 1024 };
        var cmd = new SteamCmdService(import, options, runner, new MemoryLogger());
        var admin = new WorkshopAdminService(factory, import, cmd, new WorkshopMetadataClient(steam));
        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 3_246_316_298UL, ("hero_selection.lua", "x"));
            return new WorkshopProcessResult(0, false, false, "Success");
        };
        foreach (var older in admin.ListHosted().Where(i => i.SourceId == 3_246_316_298UL).ToList()) admin.Delete(older.Id);
        admin.Delete(alias.PublishedFileId);
        admin.StartFetch("3246316298", "GPL", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        var fetched = admin.ListHosted().FirstOrDefault(i => i.SourceId == 3_246_316_298UL);
        var fetchedRow = fetched == null ? null : GetRow(factory, fetched.Id);
        check(fetched != null && fetchedRow != null && fetched.Title == "Open Hyper AI [7.41]" && fetched.Description.StartsWith("ALL 127 heroes", StringComparison.Ordinal) && fetched.TimeUpdated == 1776469765 && fetchedRow.PreviewFile == "preview.jpg" && fetchedRow.Source == "steamcmd" && fetchedRow.FileSize != 3879555,
            "fetch: with the recorded Steam answer the aliased item gets its real title, description, update date and preview; the size stays the package's");
        check(admin.FetchStatus.Success && !admin.FetchStatus.Message.Contains("not fetched"), "fetch: no note when everything came through");
        var requestsBeforeFetch = steam.Requests.Count;
        steam.Respond = request => request.Method == HttpMethod.Post ? new HttpResponseMessage((HttpStatusCode)429) : new HttpResponseMessage(HttpStatusCode.NotFound);
        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 855965029UL, ("hero_selection.lua", "x"));
            Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "steamapps", "workshop"));
            File.WriteAllText(WorkshopAcf.PathFor(request.WorkingDirectory), "\"AppWorkshop\"\n{\n\"WorkshopItemsInstalled\"\n{\n\"855965029\"\n{\n\"timeupdated\"\t\t\"1702389256\"\n}\n}\n}\n");
            return new WorkshopProcessResult(0, false, false, "Success");
        };
        admin.Delete(855965029UL); // the real-folder check may have imported it already
        admin.StartFetch("855965029", "GPL", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        var own = GetRow(factory, 855965029UL);
        check(admin.FetchStatus.Success && admin.FetchStatus.Message.Contains("not fetched (Steam answered HTTP 429)") && own.Title == "Workshop item 855965029" && own.TimeUpdated == 1702389256 && own.SourceId == 0,
            "fetch: when Steam does not answer the import still succeeds, the message says why, the title is the placeholder and the update date comes from steamcmd's acf");
        steam.Respond = request => request.Method == HttpMethod.Post ? Json(real2) : new HttpResponseMessage(HttpStatusCode.NotFound);
        runner.Behavior = request => { WriteTree(request.WorkingDirectory, 855965029UL, ("hero_selection.lua", "x")); return new WorkshopProcessResult(0, false, false, "Success"); };
        admin.StartFetch("855965029", "GPL", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        own = GetRow(factory, 855965029UL);
        check(admin.FetchStatus.Success && own.Title == "Ranked Matchmaking AI" && own.TimeUpdated == 1702389256 && admin.FetchStatus.Message.Contains("HTTP 404"), "fetch: a refetch fills the placeholder; a preview that cannot be downloaded is named in the message");
        runner.Behavior = request => { WriteTree(request.WorkingDirectory, 855965029UL, ("hero_selection.lua", "x")); return new WorkshopProcessResult(0, false, false, "Success"); };
        steam.Respond = request => request.Method == HttpMethod.Post ? Json(real2.Replace("Ranked Matchmaking AI", "Renamed on Steam")) : new HttpResponseMessage(HttpStatusCode.NotFound);
        admin.StartFetch("855965029", "GPL", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(GetRow(factory, 855965029UL).Title == "Renamed on Steam" && GetRow(factory, 855965029UL).MetaLocks == 0 && steam.Requests.Count > requestsBeforeFetch, "fetch: text that came from Steam (no lock) is refreshed by a refetch");
        steam.Respond = request => request.Method == HttpMethod.Post ? Json(real2) : new HttpResponseMessage(HttpStatusCode.NotFound);
        admin.Update(855965029UL, "Renamed by me", GetRow(factory, 855965029UL).Description, "GPL", "");
        check(GetRow(factory, 855965029UL).MetaLocks == WorkshopMetaLocks.Title, "edit: changing the title locks it (and only it)");
        admin.StartFetch("855965029", "GPL", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(GetRow(factory, 855965029UL).Title == "Renamed by me", "fetch: a title the admin edited is not overwritten by the steamcmd refetch");

        RunMetadataButtonChecks(factory, storage, import, admin, steam, real2, check);
        RunCompatibilityChecks(work, check);
    }

    private static void RunMetadataButtonChecks(IDbContextFactory<SteamDbContext> factory, WorkshopStorage storage, WorkshopImportService import, WorkshopAdminService admin, StubHandler steam, string real2, Action<bool, string> check)
    {
        const ulong id = 855965029UL;
        void Wait() => admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(WorkshopAdminService.CanFetchMetadata(id, 0) && WorkshopAdminService.CanFetchMetadata(2_000_000_001UL, 3_246_316_298UL) && WorkshopAdminService.CanFetchMetadata(4_300_001, 0) &&
              !WorkshopAdminService.CanFetchMetadata(2_000_000_001UL, 0) && !WorkshopAdminService.CanFetchMetadata(2_147_483_647UL, 0) && WorkshopAdminService.CanFetchMetadata(2_000_000_000UL, 0),
            "button: Fetch metadata is offered for a row with a Steam id (own id or source id) and hidden for purely local alias rows");
        var localFolder = Path.Combine(Path.GetTempPath(), "skynet-meta-local-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(localFolder);
        File.WriteAllText(Path.Combine(localFolder, "hero_selection.lua"), "x");
        var localItem = import.ImportFolder(localFolder, new WorkshopImportRequest());
        try { Directory.Delete(localFolder, true); } catch { /* best effort */ }
        var refusedLocal = admin.StartMetadataFetch(localItem.PublishedFileId, false);
        check(localItem.Success && !refusedLocal.Success && refusedLocal.Message.Contains("purely local") && admin.FetchStatus.State != "running", "button: a purely local item is refused and nothing starts");
        check(!admin.StartMetadataFetch(9_999_999_999UL, false).Success, "button: an unknown id is refused");

        var postedIds = new List<string>();
        var previewBody = MakeJpeg(800, 450, 3000);
        steam.Respond = request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                postedIds.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return Json(real2);
            }

            return Raw(previewBody, previewBody[0] == 0x89 ? "image/png" : "image/jpeg");
        };
        var before = GetRow(factory, id);
        var started = admin.StartMetadataFetch(id, false);
        var busy = admin.StartMetadataFetch(id, false);
        Wait();
        var after = GetRow(factory, id);
        var revisionDirectory = storage.RevisionDirectory(570, id, after.Revision);
        check(started.Success && (!busy.Success || busy.Message.Length > 0) && admin.FetchStatus.Success && admin.FetchStatus.Message.StartsWith("Metadata updated from Steam", StringComparison.Ordinal), "button: the fetch runs in the job slot and reports success");
        check(after.PreviewFile == "preview.jpg" && File.Exists(Path.Combine(revisionDirectory, "preview.jpg")) && after.MetaRev > before.MetaRev && after.SteamSubscriptions == 3724255 && after.SteamFavorited == 2295 && after.SteamViews == 260413 && after.SteamSnapshotAt > 0 &&
              after.SteamFileSize == 11020603 && after.FileSize == before.FileSize && after.SteamCreatorId == 76561198047033379UL && after.MetaSource == "steam" && after.TimeUpdated == 1702389256 && after.TimeCreated == 1486131617 && postedIds[0].Contains("855965029"),
            "button: preview, counters, Steam dates and creator are stored; the package size is untouched; MetaRev goes up");
        check(after.Title == "Renamed by me" && admin.FetchStatus.Message.Contains("itle kept"), "button: a locked title is kept and the message says so");
        var dto = MapClientItem(after, 5);
        check(dto.Stats["0"] == 3724255 && dto.Stats["1"] == 2295 && dto.Stats["6"] == 260413 && dto.PreviewUrl.EndsWith("&m=" + after.MetaRev, StringComparison.Ordinal) && dto.FileSize == after.FileSize && dto.SteamSnapshotAt == after.SteamSnapshotAt,
            "client item: stat 0 is the Steam snapshot, the preview address carries m=<MetaRev>, the size is the package's");
        var noSnapshot = MapClientItem(new Persistence.Entities.WorkshopItemRecord { PublishedFileId = 5, Hosted = true }, 5);
        check(noSnapshot.Stats["0"] == 5, "client item: without a snapshot stat 0 is the local subscriber count");

        // Overwrite clears the lock of the fields it writes.
        admin.StartMetadataFetch(id, true);
        Wait();
        after = GetRow(factory, id);
        check(after.Title == "Ranked Matchmaking AI" && (after.MetaLocks & WorkshopMetaLocks.Title) == 0, "button: 'Overwrite my edits' replaces the title and clears its lock");

        // Edit form: CRLF against LF is not an edit; a real change locks.
        SetHostedRow(factory, id, r => { r.Description = "line one\nline two"; r.MetaLocks = 0; });
        admin.Update(id, "Ranked Matchmaking AI", "line one\r\nline two", "GPL", "");
        check(GetRow(factory, id).MetaLocks == 0, "edit: a textarea's CRLF against the stored LF does not lock the description");
        admin.Update(id, "Ranked Matchmaking AI", "line one\r\nline 2", "GPL", "");
        check(GetRow(factory, id).MetaLocks == WorkshopMetaLocks.Description, "edit: a changed description locks it");

        // Preview lock.
        SetHostedRow(factory, id, r => r.MetaLocks |= WorkshopMetaLocks.Preview);
        previewBody = MakePng(64, 64, 500);
        admin.StartMetadataFetch(id, false);
        Wait();
        after = GetRow(factory, id);
        check(after.PreviewFile == "preview.jpg" && admin.FetchStatus.Message.Contains("preview kept"), "button: an uploaded preview (lock) is kept");
        SetHostedRow(factory, id, r => r.MetaLocks = 0);

        // Guard: an import of the same id running blocks it, nothing changes.
        var revBefore = GetRow(factory, id).MetaRev;
        WorkshopImportGuard.TryBegin(id);
        admin.StartMetadataFetch(id, false);
        Wait();
        WorkshopImportGuard.End(id);
        check(!admin.FetchStatus.Success && admin.FetchStatus.Message.Contains("import of this item is running") && GetRow(factory, id).MetaRev == revBefore, "button: while an import of the item runs the fetch is refused and the row is untouched");

        // A missing revision folder fails cleanly.
        var folder = storage.RevisionDirectory(570, id, GetRow(factory, id).Revision);
        var moved = folder + "-moved";
        Directory.Move(folder, moved);
        previewBody = MakePng(64, 64, 500);
        var rowBefore = GetRow(factory, id);
        admin.StartMetadataFetch(id, false);
        Wait();
        var rowAfter = GetRow(factory, id);
        Directory.Move(moved, folder);
        check(!admin.FetchStatus.Success && admin.FetchStatus.Message.Contains("revision folder is missing") && rowAfter.MetaRev == rowBefore.MetaRev && rowAfter.Title == rowBefore.Title && rowAfter.PreviewFile == rowBefore.PreviewFile && !Directory.Exists(moved),
            "button: a missing revision folder fails cleanly and leaves the row as it was");

        // Steam says no.
        steam.Respond = request => new HttpResponseMessage((HttpStatusCode)429);
        admin.StartMetadataFetch(id, false);
        Wait();
        check(!admin.FetchStatus.Success && admin.FetchStatus.Message.Contains("HTTP 429") && GetRow(factory, id).MetaRev == rowBefore.MetaRev, "button: a Steam refusal is named and changes nothing");
        steam.Respond = request => request.Method == HttpMethod.Post ? Json(real2.Replace("\"banned\":0", "\"banned\":1")) : Raw(previewBody, "image/png");
        admin.StartMetadataFetch(id, false);
        Wait();
        check(admin.FetchStatus.Success && admin.FetchStatus.Message.Contains("banned") && GetRow(factory, id).Visibility == WorkshopConstants.VisibilityPrivate && !GetRow(factory, id).Banned, "button: a banned item on Steam is reported and its visibility here is untouched");

        // ---- manual preview upload ------------------------------------------------------------------------------------------
        var okPng = MakePng(256, 144, 900);
        var uploaded = admin.SetPreview(id, okPng);
        after = GetRow(factory, id);
        var dir = storage.RevisionDirectory(570, id, after.Revision);
        check(uploaded.Success && after.PreviewFile == "preview.png" && (after.MetaLocks & WorkshopMetaLocks.Preview) != 0 && File.Exists(Path.Combine(dir, "preview.png")) && !File.Exists(Path.Combine(dir, "preview.jpg")) && File.ReadAllBytes(Path.Combine(dir, "preview.png")).SequenceEqual(okPng),
            "upload: a png replaces the preview, removes the other type and locks it against Steam");
        var revAfterUpload = after.MetaRev;
        var attempts = new (string Name, byte[] Bytes)[]
        {
            ("html", Encoding.ASCII.GetBytes("<html><script>alert(1)</script></html>")), ("gif", Encoding.ASCII.GetBytes("GIF89a......")), ("5000x5000", MakePng(5000, 5000)), ("4096x4096", MakePng(4096, 4096)),
            ("3 MB", new byte[3 * 1024 * 1024]), ("empty", Array.Empty<byte>()), ("bad ihdr", MakePng(16, 16, 40, "tEXt"))
        };
        check(attempts.All(a => !admin.SetPreview(id, a.Bytes).Success) && GetRow(factory, id).MetaRev == revAfterUpload && File.ReadAllBytes(Path.Combine(dir, "preview.png")).SequenceEqual(okPng), "upload: html, gif, oversize pixels, over 2 MB, empty and a bad header are refused and nothing changes");
        WorkshopImportGuard.TryBegin(id);
        var guarded = admin.SetPreview(id, MakeJpeg(64, 64, 300));
        WorkshopImportGuard.End(id);
        check(!guarded.Success && guarded.Message.Contains("import of this item is running") && GetRow(factory, id).PreviewFile == "preview.png", "upload: refused while an import of the item runs");
        var jpegUpload = MakeJpeg(300, 200, 700);
        check(admin.SetPreview(id, jpegUpload).Success && GetRow(factory, id).PreviewFile == "preview.jpg" && !File.Exists(Path.Combine(dir, "preview.png")), "upload: a jpeg replaces a png (one preview file at a time)");
        Directory.Move(dir, dir + "-gone");
        var noFolder = admin.SetPreview(id, okPng);
        Directory.Move(dir + "-gone", dir);
        check(!noFolder.Success && noFolder.Message.Contains("revision folder is missing") && GetRow(factory, id).PreviewFile == "preview.jpg", "upload: a missing revision folder fails cleanly");
        check(!admin.SetPreview(2_000_000_999UL, okPng).Success, "upload: an unknown item is refused");
        steam.Respond = request => request.Method == HttpMethod.Post ? Json(real2) : Raw(MakePng(99, 99, 100), "image/png");
        admin.StartMetadataFetch(id, false);
        Wait();
        check(GetRow(factory, id).PreviewFile == "preview.jpg" && File.ReadAllBytes(Path.Combine(dir, "preview.jpg")).SequenceEqual(jpegUpload), "upload: a Fetch metadata without 'Overwrite my edits' keeps the uploaded preview");
        admin.StartMetadataFetch(id, true);
        Wait();
        after = GetRow(factory, id);
        check(after.PreviewFile == "preview.png" && (after.MetaLocks & WorkshopMetaLocks.Preview) == 0, "upload: with 'Overwrite my edits' Steam's preview replaces it and the lock is cleared");

        // Same extension: the image is replaced under the same name and the lock must still go.
        check(admin.SetPreview(id, MakePng(70, 70, 400)).Success && (GetRow(factory, id).MetaLocks & WorkshopMetaLocks.Preview) != 0, "upload: (same type) a png upload locks the preview again");
        admin.StartMetadataFetch(id, true);
        Wait();
        after = GetRow(factory, id);
        check(after.PreviewFile == "preview.png" && (after.MetaLocks & WorkshopMetaLocks.Preview) == 0 && File.ReadAllBytes(Path.Combine(dir, "preview.png")).Length == 100,
            "upload: 'Overwrite my edits' with Steam's image of the SAME type replaces the file and clears the lock");
        admin.StartMetadataFetch(id, false);
        Wait();
        check(!admin.FetchStatus.Message.Contains("preview kept"), "upload: the next normal fetch no longer claims to keep an upload");

        // An edit made while the fetch waits for the preview download is not lost.
        SetHostedRow(factory, id, r => { r.MetaLocks = 0; r.Title = "Steam title before"; });
        using var downloadStarted = new ManualResetEventSlim(false);
        using var releaseDownload = new ManualResetEventSlim(false);
        steam.Respond = request =>
        {
            if (request.Method == HttpMethod.Post) return Json(real2);
            downloadStarted.Set();
            releaseDownload.Wait(TimeSpan.FromSeconds(20));
            return Raw(MakePng(50, 50, 120), "image/png");
        };
        admin.StartMetadataFetch(id, false);
        var began = downloadStarted.Wait(TimeSpan.FromSeconds(20));
        var duringEdit = admin.Update(id, "Edited while fetching", GetRow(factory, id).Description, "GPL", "");
        releaseDownload.Set();
        Wait();
        after = GetRow(factory, id);
        check(began && duringEdit.Success && after.Title == "Edited while fetching" && (after.MetaLocks & WorkshopMetaLocks.Title) != 0 && after.PreviewFile == "preview.png",
            "race: a title edited while the fetch downloads the preview survives (the fetch re-reads the locks before it writes)");
    }

    private static void RunWorkshopMigrationV9Checks(string work, Action<bool, string> check)
    {
        foreach (var from in new[] { 8, 7 })
        {
            var path = Path.Combine(work, $"v{from}-to-9.db");
            using var context = new SteamDbContext(new DbContextOptionsBuilder<SteamDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
            context.Database.EnsureCreated();
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            Persistence.Entities.WorkshopItemRecord Row(ulong id, string title, string description) =>
                new() { PublishedFileId = id, ConsumerAppId = 570, CreatorAppId = 570, Hosted = true, Title = title, Description = description, Tags = "", FileName = "", Metadata = "", PreviewUrl = "", Kind = "botscript", ContentSha256 = "", PreviewFile = "", License = "", SourceNote = "", Source = "" };
            context.WorkshopItems.AddRange(Row(1, "Workshop item 1", ""), Row(2, "My own name", ""), Row(3, "Workshop item 12x", "text"), Row(4, "Workshop item 4", "typed"), Row(5, "Workshop item ", ""), Row(6, "", ""));
            context.WorkshopItems.Add(new Persistence.Entities.WorkshopItemRecord { PublishedFileId = 7, ConsumerAppId = 570, CreatorAppId = 570, Hosted = false, Title = "Client row", Description = "client text" });
            context.SaveChanges();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            connection.Open();
            foreach (var column in new[] { "MetaSource", "MetaLocks", "MetaRev", "SteamSubscriptions", "SteamFavorited", "SteamViews", "SteamSnapshotAt", "SteamCreatorId", "SteamFileSize" })
            {
                context.Database.ExecuteSqlRaw($"ALTER TABLE WorkshopItems DROP COLUMN {column};");
            }

            context.Database.ExecuteSqlRaw($"UPDATE SchemaVersions SET Version = {from} WHERE Component='steam-core';");
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            long Locks(ulong id) => ScalarLong(connection, $"SELECT MetaLocks FROM WorkshopItems WHERE PublishedFileId={id}");
            var summary = ScalarLong(connection, "SELECT SUM(MetaLocks * 1000 + LENGTH(MetaSource) * 10 + PublishedFileId) FROM WorkshopItems");
            check(ScalarLong(connection, "SELECT Version FROM SchemaVersions WHERE Component='steam-core'") == 9 && ScalarLong(connection, "SELECT COUNT(*) FROM pragma_table_info('WorkshopItems') WHERE name IN ('MetaSource','MetaLocks','MetaRev','SteamSubscriptions','SteamFavorited','SteamViews','SteamSnapshotAt','SteamCreatorId','SteamFileSize')") == 9,
                $"schema: v{from} -> v9 adds the nine metadata columns");
            check(Locks(1) == 0 && Locks(2) == 1 && Locks(3) == 3 && Locks(4) == 2 && Locks(5) == 1 && Locks(6) == 0 && Locks(7) == 0,
                $"schema: v{from} -> v9 locks only text the admin edited (placeholder 'Workshop item <digits>' with empty description stays unlocked; the client row is untouched)");
            check(ScalarLong(connection, "SELECT COUNT(*) FROM WorkshopItems WHERE MetaSource = 'manual'") == 4 && ScalarLong(connection, "SELECT COUNT(*) FROM WorkshopItems WHERE MetaSource = ''") == 3, $"schema: v{from} -> v9 marks the locked rows 'manual' and no other");
            context.Database.ExecuteSqlRaw("UPDATE SchemaVersions SET Version = 8 WHERE Component='steam-core';");
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            context.Database.ExecuteSqlRaw("UPDATE WorkshopItems SET MetaLocks = 0, MetaSource = 'steam' WHERE PublishedFileId = 2;");
            context.Database.ExecuteSqlRaw("UPDATE SchemaVersions SET Version = 8 WHERE Component='steam-core';");
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            check(Locks(2) == 0 && ScalarLong(connection, "SELECT SUM(MetaLocks * 1000 + LENGTH(MetaSource) * 10 + PublishedFileId) FROM WorkshopItems") != 0 && summary != 0, $"schema: v{from} -> v9 run again does not touch a row that already has a source (a Steam-filled row is not re-locked)");
        }
    }

    private static void RunCompatibilityChecks(string work, Action<bool, string> check)
    {
        var dota = Path.Combine(work, "dota-copy", "game", "dota");
        Directory.CreateDirectory(dota);
        string Inf(string text) { File.WriteAllText(Path.Combine(dota, "steam.inf"), text); return Path.Combine(work, "dota-copy"); }
        check(DotaSteamInfReader.TryReadVersionDate(Inf("ClientVersion=7005\nVersionDate=Dec 03 2026\nVersionTime=12:00:00\n"), out var d) && d == new DateTime(2026, 12, 3) && d.Kind == DateTimeKind.Utc, "indicator: VersionDate 'Dec 03 2026' is read as that UTC day");
        check(DotaSteamInfReader.TryReadVersionDate(Inf("VersionDate=Dec 3 2026"), out var d2) && d2 == new DateTime(2026, 12, 3) && DotaSteamInfReader.TryReadVersionDate(Inf("VersionDate = Jan 31 2027"), out var d3) && d3 == new DateTime(2027, 1, 31), "indicator: the one-digit day and spaces around '=' are accepted");
        check(!DotaSteamInfReader.TryReadVersionDate(Inf("VersionDate=Foo 99 2026"), out _) && !DotaSteamInfReader.TryReadVersionDate(Inf("ClientVersion=7005"), out _) && !DotaSteamInfReader.TryReadVersionDate(Inf("VersionDate="), out _) && !DotaSteamInfReader.TryReadVersionDate(Inf("VersionDate=" + new string('9', 5000)), out _), "indicator: a bad date, a missing key and an empty value give no date");
        check(!DotaSteamInfReader.TryReadVersionDate(null, out _) && !DotaSteamInfReader.TryReadVersionDate("", out _) && !DotaSteamInfReader.TryReadVersionDate(Path.Combine(work, "no-such-dota"), out _) && !DotaSteamInfReader.TryReadVersionDate("bad\0path", out _), "indicator: no path, an empty path, a folder without steam.inf and an invalid path give no date");

        static uint Unix(int y, int m, int day) => (uint)new DateTimeOffset(y, m, day, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var build = new DateTime(2026, 12, 3);
        check(WorkshopCompatibility.Position(Unix(2026, 4, 17), build) == "before" && WorkshopCompatibility.Position(Unix(2026, 12, 1), build) == "before" && WorkshopCompatibility.Position(Unix(2026, 12, 2), build) == "around" &&
              WorkshopCompatibility.Position(Unix(2026, 12, 3), build) == "around" && WorkshopCompatibility.Position(Unix(2026, 12, 4), build) == "around" && WorkshopCompatibility.Position(Unix(2026, 12, 5), build) == "after" && WorkshopCompatibility.Position(Unix(2027, 3, 1), build) == "after",
            "indicator: before / around (one day either side) / after");
        var sentence = WorkshopCompatibility.Describe(Unix(2026, 4, 17), new WorkshopDotaBuild(build, 7005));
        check(sentence == "Item last updated 2026-04-17. This server's Dota copy: build Dec 03 2026 (client 7005). Item updated before this server's Dota build.", "indicator: the sentence names the date, the server's Dota copy and the client version");
        check(WorkshopCompatibility.Describe(Unix(2026, 4, 17), null) == "Item last updated 2026-04-17. Dota version of this server unknown." && WorkshopCompatibility.Describe(0, new WorkshopDotaBuild(build, 7005)) == "" &&
              WorkshopCompatibility.Describe(Unix(2026, 4, 17), new WorkshopDotaBuild(build, 0)).Contains("build Dec 03 2026.", StringComparison.Ordinal), "indicator: no Dota path -> 'unknown'; no item date -> nothing; no client version -> omitted");
        check(new[] { Unix(2026, 4, 17), Unix(2026, 12, 3), Unix(2027, 6, 1) }.Select(u => WorkshopCompatibility.Describe(u, new WorkshopDotaBuild(build, 7005)).ToLowerInvariant()).All(t => !t.Contains("update available") && !t.Contains("may need") && !t.Contains("outdated") && !t.Contains("incompatible") && !t.Contains("warning")),
            "indicator: neutral wording in every state (no warning, no 'may need an update')");
    }
}
