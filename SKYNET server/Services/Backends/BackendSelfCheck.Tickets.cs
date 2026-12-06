using System.Security.Cryptography;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

public static partial class BackendSelfCheck
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Add(formatter(state, exception) + (exception == null ? string.Empty : " " + exception));
        }
    }

    private static string Field(TsValue value, string name)
    {
        return value is TsObjectValue o && o.Value.GetField(name) is { } f ? f.ToString() ?? string.Empty : string.Empty;
    }

    /// <summary>The length-bearing fields of the outer ticket message: declared user data length and encrypted block length (the CRC varint varies in width and is ignored).</summary>
    private static (uint UserLength, int EncryptedLength) TicketShape(byte[] ticket)
    {
        uint userLength = uint.MaxValue;
        var encryptedLength = -1;
        var position = 0;
        uint Varint()
        {
            uint value = 0;
            for (var shift = 0; ; shift += 7)
            {
                var b = ticket[position++];
                value |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
            }
        }

        while (position < ticket.Length)
        {
            var tag = Varint();
            if ((tag & 7) == 2)
            {
                var length = (int)Varint();
                if (tag >> 3 == 5) encryptedLength = length;
                position += length;
            }
            else
            {
                var value = Varint();
                if (tag >> 3 == 3) userLength = value;
            }
        }

        return (userLength, encryptedLength);
    }

    /// <summary>Decoder round trip and damage matrix, key provisioning, the manifest flag and the two host functions.</summary>
    private static void TicketChecks(string root, Action<bool, string> check)
    {
        const uint app = 504370;
        // A SteamID64 above 2^53: it must survive as text, never as a double.
        const ulong steamId = 76561198000000123UL;
        var key = RandomNumberGenerator.GetBytes(32);
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ticket = EncryptedAppTicketCodec.Create(steamId, app, [1, 2, 3], key, now, now + 3600, tagged: true);
        var plainTicket = EncryptedAppTicketCodec.Create(steamId, app, [1, 2, 3], key, now, now + 3600);

        check(EncryptedAppTicketCodec.TryDecode(ticket, key, out var decoded, requireTag: true) && decoded.SteamId == steamId && decoded.AppId == app && decoded.IssueTime == now && decoded.ValidUntil == now + 3600,
            "tickets: Create then TryDecode returns the SteamID64, AppID and times");
        check(EncryptedAppTicketCodec.TryDecode(plainTicket, key, out _) && !EncryptedAppTicketCodec.TryDecode(plainTicket, key, out _, requireTag: true),
            "tickets: an untagged ticket decodes only when no tag is required");
        check(!EncryptedAppTicketCodec.TryDecode(ticket, RandomNumberGenerator.GetBytes(32), out _, requireTag: true), "tickets: a wrong key is rejected");
        check(!EncryptedAppTicketCodec.TryDecode(ticket, key.AsSpan(0, 16), out _, requireTag: true), "tickets: a key of the wrong length is rejected");

        // Every bit of every byte, for a tagged ticket (tag required) and an untagged one (the old rule must now hold too).
        var flipped = 0;
        var flippedPlain = 0;
        for (var i = 0; i < ticket.Length; i++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var copy = (byte[])ticket.Clone();
                copy[i] ^= (byte)(1 << bit);
                if (EncryptedAppTicketCodec.TryDecode(copy, key, out _, requireTag: true))
                {
                    flipped++;
                }
            }
        }

        for (var i = 0; i < plainTicket.Length; i++)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                var copy = (byte[])plainTicket.Clone();
                copy[i] ^= (byte)(1 << bit);
                if (EncryptedAppTicketCodec.TryDecode(copy, key, out _))
                {
                    flippedPlain++;
                }
            }
        }

        check(flipped == 0, "tickets: every flipped bit of the " + ticket.Length + " bytes of a tagged ticket is rejected (" + flipped + " accepted)");
        check(flippedPlain == 0, "tickets: every flipped bit of the " + plainTicket.Length + " bytes of an untagged ticket is rejected (" + flippedPlain + " accepted; non-canonical varints included)");

        // Several encodings of one ticket.
        var longTag = new byte[] { 0x88, 0x00 }.Concat(ticket.Skip(1)).ToArray();
        var overflow = new byte[] { 0x08, 0x81, 0x80, 0x80, 0x80, 0x70 }.Concat(ticket.Skip(2)).ToArray();
        check(!EncryptedAppTicketCodec.TryDecode(longTag, key, out _, requireTag: true) && !EncryptedAppTicketCodec.TryDecode(overflow, key, out _, requireTag: true),
            "tickets: a non-minimal varint and a varint with overflow bits are rejected");
        var canonical = Convert.ToBase64String(ticket);
        var variants = new[] { canonical.Insert(8, " "), canonical.Insert(12, "\n"), canonical + " ", canonical.TrimEnd('='), canonical.Replace('+', '-').Replace('/', '_') };
        var canonicalOk = SteamTicketVerifier.TryVerify(canonical, app, key, now, out var viaText);
        check(variants.Where(v => v != canonical).All(v => !SteamTicketVerifier.TryVerify(v, app, key, now, out _)) && canonicalOk,
            "tickets: only the canonical base64 text is accepted (whitespace, missing padding, URL-safe alphabet are not)");
        // A length that is not a multiple of 3 has padding characters whose unused bits must be zero.
        // The ticket length varies (the CRC32 is a 1 to 5 byte varint), so try user data lengths until the text is padded.
        var padded = string.Empty;
        for (var extra = 16; extra < 22 && !padded.Contains('='); extra++)
        {
            padded = Convert.ToBase64String(EncryptedAppTicketCodec.Create(steamId, app, new byte[extra], key, now, now + 3600, tagged: true));
        }

        canonical = padded;
        var padAt = canonical.IndexOf('=');
        check(padAt > 0, "tickets: the padded test ticket has padding characters");
        if (padAt > 0)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
            var changed = canonical[..(padAt - 1)] + alphabet[alphabet.IndexOf(canonical[padAt - 1]) ^ 1] + canonical[padAt..];
            check(SteamTicketVerifier.TryVerify(canonical, app, key, now, out _) && !SteamTicketVerifier.TryVerify(changed, app, key, now, out _), "tickets: non-canonical trailing base64 bits are rejected");
        }

        check(viaText.TicketId.Length > 0 && SteamTicketVerifier.TryVerify(Convert.ToBase64String(ticket), app, key, now, out var again2) && again2.TicketId == viaText.TicketId, "tickets: the ticket id is stable for one ticket");

        // The forgery of the validation: client-chosen user data holding a complete forged plaintext for another SteamID.
        const ulong victim = 76561198000000999UL;
        var attackData = EncryptedAppTicketForgery.ForgedUserData(victim, app, now, now + 3600);
        var issuedToAttacker = EncryptedAppTicketCodec.Create(steamId, app, attackData, key, now, now + 3600);
        var forged = EncryptedAppTicketForgery.Cut(issuedToAttacker, attackData);
        check(EncryptedAppTicketCodec.TryDecode(forged, key, out var forgedId) && forgedId.SteamId == victim,
            "forgery: the attack works against an untagged ticket (the scenario is real: it decodes as the victim)");
        check(!EncryptedAppTicketCodec.TryDecode(forged, key, out _, requireTag: true) && !SteamTicketVerifier.TryVerify(Convert.ToBase64String(forged), app, key, now, out _),
            "forgery: the same forged ticket is REJECTED where a tag is required");
        var taggedIssued = EncryptedAppTicketCodec.Create(steamId, app, attackData, key, now, now + 3600, tagged: true);
        check(!EncryptedAppTicketCodec.TryDecode(EncryptedAppTicketForgery.Cut(taggedIssued, attackData), key, out _, requireTag: true),
            "forgery: even when the server kept the attacker's user data, a tagged ticket cannot be cut into another SteamID");

        var truncated = 0;
        for (var length = 0; length < ticket.Length; length++)
        {
            if (EncryptedAppTicketCodec.TryDecode(ticket.AsSpan(0, length), key, out _))
            {
                truncated++;
            }
        }

        check(truncated == 0, "tickets: truncation at every offset is rejected (" + truncated + " accepted)");
        check(!EncryptedAppTicketCodec.TryDecode([.. ticket, 0], key, out _), "tickets: a trailing byte is rejected");
        check(!EncryptedAppTicketCodec.TryDecode(new byte[EncryptedAppTicketCodec.MaxTicketBytes + 1], key, out _), "tickets: more than 64 KiB is rejected");
        check(!EncryptedAppTicketCodec.TryDecode(new byte[200], key, out _) && !EncryptedAppTicketCodec.TryDecode([], key, out _), "tickets: zeros and empty input are rejected");

        var text = Convert.ToBase64String(ticket);
        check(SteamTicketVerifier.TryVerify(text, app, key, now, out var verified) && verified.SteamId == steamId, "tickets: the verifier accepts a valid ticket");
        check(!SteamTicketVerifier.TryVerify(text, app + 1, key, now, out _), "tickets: a ticket of another AppID is rejected");
        check(!SteamTicketVerifier.TryVerify(text, app, key, now + 3600, out _), "tickets: a ticket past validUntil is rejected");
        check(!SteamTicketVerifier.TryVerify(new string('A', SteamTicketVerifier.MaxBase64Chars + 4), app, key, now, out _) && !SteamTicketVerifier.TryVerify("not base64!", app, key, now, out _) && !SteamTicketVerifier.TryVerify("", app, key, now, out _),
            "tickets: oversize, malformed and empty text are rejected");

        // Key provisioning.
        var keyFolder = Path.Combine(root, "ticketkeys");
        Directory.CreateDirectory(keyFolder);
        var iniPath = Path.Combine(keyFolder, "encrypted-app-ticket-keys.ini");
        var templatePath = Path.Combine(keyFolder, "template.ini");
        File.WriteAllText(templatePath, "[EncryptedAppTicketKeys]\n480 = ED9386073647CEA58B7721490D59ED445723F0F66E7414E1533BA33CD803BDBD\n");
        var keyLog = new CapturingLogger<EncryptedAppTicketKeyStore>();
        var store = new EncryptedAppTicketKeyStore(iniPath, templatePath, keyLog);
        check(!store.TryGetKey(app, out _), "ticket keys: a fresh store has no key for the app");

        var backends = Path.Combine(root, "ticketmodules");
        Module(backends, "optin", "{\"id\":\"optin\",\"enabled\":true,\"appIds\":[504370],\"encryptedAppTickets\":true,\"hosts\":[\"optin.selftest.test\"]}", "export function handle(): number { return 1; }");
        Module(backends, "plain", "{\"id\":\"plain\",\"enabled\":true,\"appIds\":[777001],\"hosts\":[\"plain.selftest.test\"]}", "export function handle(): number { return 1; }");
        Module(backends, "optoff", "{\"id\":\"optoff\",\"enabled\":false,\"appIds\":[777002],\"encryptedAppTickets\":true,\"hosts\":[\"optoff.selftest.test\"]}", "export function handle(): number { return 1; }");
        Module(backends, "badflag", "{\"id\":\"badflag\",\"enabled\":true,\"appIds\":[777003],\"encryptedAppTickets\":\"yes\",\"hosts\":[\"badflag.selftest.test\"]}", "export function handle(): number { return 1; }");
        var tickets = new BackendCatalog(backends);
        check(tickets.Find("optin")!.EncryptedAppTickets && !tickets.Find("plain")!.EncryptedAppTickets, "manifest: encryptedAppTickets defaults to false and is read when true");
        check(tickets.Find("badflag")!.Error != null && tickets.Find("badflag")!.Error!.Contains("invalid backend.json"), "manifest: a non-boolean encryptedAppTickets is rejected");

        var provisioner = new BackendTicketKeyProvisioner(tickets, store);
        provisioner.EnsureFor(777001);
        check(!store.TryGetKey(777001, out _) && !store.TryGetKey(777002, out _), "ticket keys: no key without the flag, nor for a disabled module");
        var ensured = provisioner.EnsureAll();
        store.TryGetKey(app, out var created);
        check(ensured == 1 && created is { Length: 32 }, "ticket keys: the startup step creates the key of the opted-in app");
        var createdKey = Convert.ToHexString(created!);
        provisioner.EnsureAll();
        provisioner.EnsureFor(app);
        check(store.TryGetKey(app, out var again) && again.SequenceEqual(created), "ticket keys: a second run keeps the same key (idempotent)");
        var reloaded = new EncryptedAppTicketKeyStore(iniPath, templatePath, new CapturingLogger<EncryptedAppTicketKeyStore>());
        check(reloaded.TryGetKey(app, out var fromDisk) && fromDisk.SequenceEqual(created) && reloaded.TryGetKey(480, out _), "ticket keys: the key is in the ini and the existing entries are kept");
        check(Directory.GetFiles(keyFolder, "*.tmp").Length == 0, "ticket keys: no temp file is left behind");
        check(!keyLog.Lines.Any(l => l.Contains(createdKey, StringComparison.OrdinalIgnoreCase)), "ticket keys: the key is in no log line");

        // A malformed entry of the app is replaced, not duplicated.
        File.WriteAllText(iniPath, "[EncryptedAppTicketKeys]\n504370 = nothex\n");
        var repaired = new EncryptedAppTicketKeyStore(iniPath, templatePath, new CapturingLogger<EncryptedAppTicketKeyStore>());
        check(repaired.EnsureKey(app) && repaired.TryGetKey(app, out _) && File.ReadAllLines(iniPath).Count(l => l.StartsWith("504370")) == 1, "ticket keys: a malformed entry is replaced by one valid key");

        if (OperatingSystem.IsWindows())
        {
            var acl = new FileInfo(iniPath).GetAccessControl();
            check(acl.AreAccessRulesProtected && acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count == 3,
                "ticket keys: the ini created by EnsureKey has a protected ACL for the owner, SYSTEM and Administrators only");
        }

        File.WriteAllText(iniPath + ".deadbeef.tmp", "stale");
        _ = new EncryptedAppTicketKeyStore(iniPath, templatePath, new CapturingLogger<EncryptedAppTicketKeyStore>());
        check(!File.Exists(iniPath + ".deadbeef.tmp"), "ticket keys: a leftover temp file is removed at startup");

        // A published key (Spacewar's, also in the template) is replaced for an opted-in app, not used.
        const string published = "ED9386073647CEA58B7721490D59ED445723F0F66E7414E1533BA33CD803BDBD";
        var rotIni = Path.Combine(keyFolder, "rotate.ini");
        File.WriteAllText(rotIni, "[EncryptedAppTicketKeys]\n504370 = " + published + "\n");
        var rotating = new EncryptedAppTicketKeyStore(rotIni, templatePath, new CapturingLogger<EncryptedAppTicketKeyStore>());
        var rotatedOk = rotating.EnsureKey(app);
        rotating.TryGetKey(app, out var rotated);
        check(rotatedOk && rotated != null && !Convert.ToHexString(rotated!).Equals(published, StringComparison.OrdinalIgnoreCase),
            "ticket keys: a published sample key of an opted-in app is rotated to a fresh one");
        check(rotating.TryGetKey(app, out var rotatedAgain) && rotatedAgain.SequenceEqual(rotated) && rotating.EnsureKey(app) && rotating.TryGetKey(app, out var rotatedThird) && rotatedThird.SequenceEqual(rotated),
            "ticket keys: the rotated key then stays (not rotated again)");

        // While creation keeps failing it is not retried (nor warned about) at once.
        var blocker = Path.Combine(keyFolder, "blocker");
        File.WriteAllText(blocker, "file");
        var failLog = new CapturingLogger<EncryptedAppTicketKeyStore>();
        var failing = new EncryptedAppTicketKeyStore(Path.Combine(blocker, "keys.ini"), templatePath, failLog);
        var warningsBefore = failLog.Lines.Count;
        var failedOnce = !failing.EnsureKey(app);
        var warningsAfterFirst = failLog.Lines.Count;
        var failedTwice = !failing.EnsureKey(app) && !failing.EnsureKey(app);
        check(failedOnce && failedTwice && warningsAfterFirst == warningsBefore + 1 && failLog.Lines.Count == warningsAfterFirst,
            "ticket keys: a failing creation warns once, then backs off");

        // The ticket issued with the stored key is the one the host function accepts; client user data is dropped for opted-in apps.
        var service = new EncryptedAppTicketService(repaired, id => id == app);
        var issued = service.Issue(steamId, app, ReadOnlySpan<byte>.Empty);
        var issuedWithData = service.Issue(steamId + 1, app, attackData);
        // The outer message holds the CRC as a varint (4 or 5 bytes by value), so the raw lengths of two tickets may differ by one byte;
        // the declared user data length (the 32-byte tag only, when the data is dropped) and the encrypted block size are what the client data would change.
        var issuedShape = TicketShape(Convert.FromBase64String(issued.TicketBase64!));
        var issuedWithDataShape = TicketShape(Convert.FromBase64String(issuedWithData.TicketBase64!));
        check(issuedWithData.Result == 1 && issuedWithDataShape == issuedShape,
            "forgery: the service drops the user data a client sends for an opted-in app");
        repaired.TryGetKey(app, out var serviceKey);
        check(SteamTicketVerifier.TryVerify(issuedWithData.TicketBase64!, app, serviceKey, now, out var issuedOwner) && issuedOwner.SteamId == steamId + 1,
            "tickets: the ticket of an opted-in app carries a tag the verifier accepts");
        var legacy = new EncryptedAppTicketService(repaired).Issue(steamId, app, [9, 9, 9]);
        check(EncryptedAppTicketCodec.TryDecode(Convert.FromBase64String(legacy.TicketBase64!), serviceKey, out _) && !EncryptedAppTicketCodec.TryDecode(Convert.FromBase64String(legacy.TicketBase64!), serviceKey, out _, requireTag: true),
            "tickets: an app without the opt-in keeps the untagged format");
        check(issued.Result == 1 && issued.TicketBase64 != null, "tickets: the service issues a ticket once a key exists");
        var withoutKey = new EncryptedAppTicketService(new EncryptedAppTicketKeyStore(Path.Combine(keyFolder, "none.ini"), templatePath, new CapturingLogger<EncryptedAppTicketKeyStore>()));
        check(withoutKey.Issue(steamId, app, ReadOnlySpan<byte>.Empty).Result == 15, "tickets: without a key the service still answers AccessDenied");

        // Host functions.
        repaired.TryGetKey(app, out var storedKey);
        var optIn = new BackendSteamTicketApi(BackendTicketSettings.For(tickets.Find("optin")!, repaired));
        var optOut = new BackendSteamTicketApi(BackendTicketSettings.For(tickets.Find("plain")!, repaired));
        var optInFunctions = optIn.Functions().ToDictionary(f => f.Name, f => f.Function);
        var optOutFunctions = optOut.Functions().ToDictionary(f => f.Name, f => f.Function);
        check(optInFunctions["beSteamTicketsEnabled"]([]) is TsBoolValue { Value: true } && optOutFunctions["beSteamTicketsEnabled"]([]) is TsBoolValue { Value: false }, "host: beSteamTicketsEnabled follows the manifest flag");
        var keyless = new BackendSteamTicketApi(new BackendTicketSettings([app], _ => null)).Functions().ToDictionary(f => f.Name, f => f.Function);
        check(keyless["beSteamTicketsEnabled"]([]) is TsBoolValue { Value: true } && keyless["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString(issued.TicketBase64!)]) is TsNull,
            "host: with the flag on and no readable key the flag stays on and every ticket is refused (no guest fallback)");
        var good = optInFunctions["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString(issued.TicketBase64!)])!;
        check(Field(good, "steamId") == steamId.ToString() && good is TsObjectValue && !Field(good, "steamId").Contains('E'), "host: beSteamTicket returns the SteamID64 as exact decimal text");
        check(optInFunctions["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString("AAAA")]) is TsNull, "host: an invalid ticket gives null");
        check(optInFunctions["beSteamTicket"]([TsValue.FromInt32(4242), TsValue.FromString(issued.TicketBase64!)]) is TsNull, "host: an app the module does not serve gives null");
        check(optOutFunctions["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString(issued.TicketBase64!)]) is TsNull, "host: a module without the flag gets null");
        var expired = Convert.ToBase64String(EncryptedAppTicketCodec.Create(steamId, app, [], storedKey, now - 7200, now - 3600, tagged: true));
        check(optInFunctions["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString(expired)]) is TsNull, "host: an expired ticket gives null");

        // The SKYNET user name of a verified Steam id: the name only, null for unknown ids, bad text and modules without the opt-in.
        string? NameOf(ulong id) => id == steamId ? "Skynet Pilot" : null;
        var names = new BackendSteamUserApi(NameOf, true).Functions().ToDictionary(f => f.Name, f => f.Function);
        var namesOff = new BackendSteamUserApi(NameOf, false).Functions().ToDictionary(f => f.Name, f => f.Function);
        check(names["beSteamUserName"]([TsValue.FromString(steamId.ToString())]) is TsStringValue { Value: "Skynet Pilot" }, "host: beSteamUserName returns the SKYNET user name of a Steam id");
        check(names["beSteamUserName"]([TsValue.FromString((steamId + 1).ToString())]) is TsNull, "host: beSteamUserName gives null for an unknown user");
        check(names["beSteamUserName"]([TsValue.FromString("abc")]) is TsNull && names["beSteamUserName"]([TsValue.FromString("")]) is TsNull && names["beSteamUserName"]([TsValue.FromString("0")]) is TsNull && names["beSteamUserName"]([TsValue.FromString("1" + new string('9', 40))]) is TsNull,
            "host: beSteamUserName gives null for ids that are not SteamID64 text");
        check(namesOff["beSteamUserName"]([TsValue.FromString(steamId.ToString())]) is TsNull, "host: a module without the ticket opt-in gets no names");
    }
}
