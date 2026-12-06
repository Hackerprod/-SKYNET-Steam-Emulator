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

    /// <summary>Decoder round trip and damage matrix, key provisioning, the manifest flag and the two host functions.</summary>
    private static void TicketChecks(string root, Action<bool, string> check)
    {
        const uint app = 504370;
        // A SteamID64 above 2^53: it must survive as text, never as a double.
        const ulong steamId = 76561198000000123UL;
        var key = RandomNumberGenerator.GetBytes(32);
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ticket = EncryptedAppTicketCodec.Create(steamId, app, [1, 2, 3], key, now, now + 3600);

        check(EncryptedAppTicketCodec.TryDecode(ticket, key, out var decoded) && decoded == new DecodedAppTicket(steamId, app, now, now + 3600),
            "tickets: Create then TryDecode returns the SteamID64, AppID and times");
        check(!EncryptedAppTicketCodec.TryDecode(ticket, RandomNumberGenerator.GetBytes(32), out _), "tickets: a wrong key is rejected");
        check(!EncryptedAppTicketCodec.TryDecode(ticket, key.AsSpan(0, 16), out _), "tickets: a key of the wrong length is rejected");

        var flipped = 0;
        for (var i = 0; i < ticket.Length; i++)
        {
            var copy = (byte[])ticket.Clone();
            copy[i] ^= 0x01;
            if (EncryptedAppTicketCodec.TryDecode(copy, key, out _))
            {
                flipped++;
            }
        }

        check(flipped == 0, "tickets: a flipped bit in any of the " + ticket.Length + " bytes is rejected (" + flipped + " accepted)");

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

        // The ticket issued with the stored key is the one the host function accepts.
        var service = new EncryptedAppTicketService(repaired);
        var issued = service.Issue(steamId, app, ReadOnlySpan<byte>.Empty);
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
        var good = optInFunctions["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString(issued.TicketBase64!)])!;
        check(Field(good, "steamId") == steamId.ToString() && good is TsObjectValue && !Field(good, "steamId").Contains('E'), "host: beSteamTicket returns the SteamID64 as exact decimal text");
        check(optInFunctions["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString("AAAA")]) is TsNull, "host: an invalid ticket gives null");
        check(optInFunctions["beSteamTicket"]([TsValue.FromInt32(4242), TsValue.FromString(issued.TicketBase64!)]) is TsNull, "host: an app the module does not serve gives null");
        check(optOutFunctions["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString(issued.TicketBase64!)]) is TsNull, "host: a module without the flag gets null");
        var expired = Convert.ToBase64String(EncryptedAppTicketCodec.Create(steamId, app, [], storedKey, now - 7200, now - 3600));
        check(optInFunctions["beSteamTicket"]([TsValue.FromInt32((int)app), TsValue.FromString(expired)]) is TsNull, "host: an expired ticket gives null");
    }
}
