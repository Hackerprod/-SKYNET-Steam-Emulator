using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET_server.Models;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

public static class SetupSelfCheck
{
    /// <summary>Run with `--verify-setup`.</summary>
    public static bool Run(Action<string>? write = null) => SteamApiStateService.RunSetupSelfCheck(write);

    /// <summary>A fresh, empty folder under SKYNET_VERIFY_SCRATCH (or the temp folder).</summary>
    public static string NewScratch(string name)
    {
        var root = Environment.GetEnvironmentVariable("SKYNET_VERIFY_SCRATCH");
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(Path.GetTempPath(), "skynet-verify");
        }

        var path = Path.Combine(root, $"setup-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}

public sealed partial class SteamApiStateService
{
    private sealed class ScratchEnvironment : IHostEnvironment
    {
        public ScratchEnvironment(string root) => ContentRootPath = root;
        public string EnvironmentName { get; set; } = "Verify";
        public string ApplicationName { get; set; } = "verify";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// <summary>
    /// Self-check of the first-run setup: when it is pending, the setup sessions, the rules, the atomic apply with
    /// rollback, the lock after completion. Nothing touches the real appsettings.json or databases. Run with `--verify-setup`.
    /// </summary>
    public static bool RunSetupSelfCheck(Action<string>? write = null)
    {
        write ??= _ => { };
        var failures = 0;
        void Check(bool condition, string name)
        {
            write($"{(condition ? "PASS" : "FAIL")} {name}");
            if (!condition)
            {
                failures++;
            }
        }

        SteamApiStateService NewService()
        {
            var service = (SteamApiStateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SteamApiStateService));
            void Set(string field, object value) =>
                typeof(SteamApiStateService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, value);
            Set("_sync", new object());
            Set("_importLock", new object());
            Set("_sessions", new Dictionary<string, ApiSession>(StringComparer.Ordinal));
            Set("_events", new List<ApiQueuedEvent>());
            Set("_flushSignal", new ManualResetEventSlim(false));
            Set("_presenceTimeout", TimeSpan.FromSeconds(90));
            Set("_sessionTimeout", TimeSpan.FromMinutes(30));
            Set("_gameServerLeaseTimeout", TimeSpan.FromSeconds(90));
            Set("_gameServerLeases", new Dictionary<ulong, DateTime>());
            Set("_gameServerOwners", new Dictionary<ulong, (ulong SteamId, string ProcessRole, string ClientInstanceId)>());
            Set("_logger", NullLogger<SteamApiStateService>.Instance);
            Set("_state", new ApiState());
            service.SetupFlushOverride = () => { };
            return service;
        }

        GameServerSettingsService NewSettings(string root, IDictionary<string, string?>? values = null)
        {
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(values ?? new Dictionary<string, string?>())
                .Build();
            return new GameServerSettingsService(new ScratchEnvironment(root), configuration, NullLogger<GameServerSettingsService>.Instance);
        }

        var scratch = SetupSelfCheck.NewScratch("main");
        const string StrongPassword = "correct horse battery";

        // ---- 1. when the wizard is pending ---------------------------------------------------------------------
        var notEvaluated = new SetupGate(Path.Combine(scratch, "g0"));
        Check(!notEvaluated.Pending, "a gate starts NOT pending");

        bool PendingFor(SteamApiStateService service, string folder)
        {
            var gate = new SetupGate(Path.Combine(scratch, folder));
            service.AttachSetupGate(gate);
            return gate.Evaluate(service.HasAdminAccount);
        }

        Check(PendingFor(NewService(), "p-empty"), "an empty database is pending");

        var pseudo = NewService();
        pseudo._state.Users[WorkshopConstants.PseudoOwnerSteamId] = new ApiUser { SteamId = WorkshopConstants.PseudoOwnerSteamId, AccountId = WorkshopConstants.PseudoOwnerAccountId, PersonaName = WorkshopConstants.PseudoOwnerName };
        Check(PendingFor(pseudo, "p-pseudo"), "only the Workshop pseudo owner => pending");

        var nonAdmin = NewService();
        nonAdmin.RegisterWeb("alice", "pw", "10.0.0.1");
        nonAdmin.RegisterWeb("bob", "pw", "10.0.0.2");
        Check(PendingFor(nonAdmin, "p-nonadmin"), "only non-admin accounts => pending");

        var legacy = NewService();
        legacy._state.Users[Individual(1000)] = new ApiUser { SteamId = Individual(1000), AccountId = 1000, PersonaName = "Legacy" };
        Check(PendingFor(legacy, "p-legacy"), "legacy Users rows without web accounts => pending");

        var withAdmin = NewService();
        withAdmin.SetupFlushOverride = () => { };
        var made = withAdmin.CompleteFirstRunSetup("owner", StrongPassword, "10.0.0.1");
        var beforeJson = JsonSerializer.Serialize(new { withAdmin._state.WebAccounts, withAdmin._state.Users, withAdmin._state.ActiveWebSteamId });
        var adminFolder = Path.Combine(scratch, "p-admin");
        Directory.CreateDirectory(adminFolder);
        File.WriteAllText(Path.Combine(adminFolder, SetupGate.LegacyCodeFileName), "stale");
        var adminGate = new SetupGate(adminFolder);
        withAdmin.AttachSetupGate(adminGate);
        var adminPending = adminGate.Evaluate(withAdmin.HasAdminAccount);
        var afterJson = JsonSerializer.Serialize(new { withAdmin._state.WebAccounts, withAdmin._state.Users, withAdmin._state.ActiveWebSteamId });
        Check(made.Status == FirstRunSetupStatus.Success && !adminPending && !adminGate.Pending, "an install with an administrator is not pending");
        Check(beforeJson == afterJson, "...and its accounts and ids are untouched byte for byte");
        Check(!File.Exists(Path.Combine(adminFolder, SetupGate.LegacyCodeFileName)), "...and a leftover setup-code.txt is deleted on a non-pending start");
        Check(adminGate.IssueSession() == null, "...and no setup session can be issued");

        var faulty = new SetupGate(Path.Combine(scratch, "p-fault"));
        Check(!faulty.Evaluate(() => throw new InvalidOperationException("state not loaded")) && !faulty.Pending, "an exception while evaluating leaves the gate NOT pending");
        Check(!typeof(SteamApiStateService).GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).Any(m => m.Name.Contains("DefaultAdmin")),
            "no default administrator code exists any more");

        var nullGate = NewService();
        Check(nullGate._setupGate == null && nullGate.RegisterWeb("free", "pw", "10.0.0.1") is { IsAdmin: false }, "with no gate (self-checks) nothing is pending and registration has no guard");

        // ---- 2. registration while pending ------------------------------------------------------------------------
        var guarded = NewService();
        var guardGate = new SetupGate(Path.Combine(scratch, "guard"));
        guardGate.Evaluate(() => false);
        guarded.AttachSetupGate(guardGate);
        Check(guarded.RegisterWeb("sneaky", "pw", "10.0.0.9") == null && guarded._state.WebAccounts.Count == 0, "RegisterWeb returns null while pending");
        guardGate.Close();
        var afterClose = guarded.RegisterWeb("normal", "pw", "10.0.0.9");
        Check(afterClose != null && !afterClose.IsAdmin, "RegisterWeb never makes an admin, also after the gate closes");

        // ---- 3. the setup sessions and the legacy code file ------------------------------------------------------
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        SetupGate NewGate(string folder)
        {
            var gate = new SetupGate(Path.Combine(scratch, folder), null, () => now);
            gate.Evaluate(() => false);
            return gate;
        }

        var g = NewGate("sessions");
        var first = g.IssueSession();
        var second = g.IssueSession();
        Check(first != null && second != null && first != second && System.Text.RegularExpressions.Regex.IsMatch(first, "^[0-9a-f]{32}$"), "a pending gate issues random 128-bit session ids");
        Check(g.IsSessionValid(first) && g.IsSessionValid(second), "several visitors hold valid sessions at once; a new one does not end the others");
        Check(!g.IsSessionValid(null) && !g.IsSessionValid("") && !g.IsSessionValid(new string('a', 500)) && !g.IsSessionValid("0123"), "missing, empty, huge and made-up session ids are invalid");
        now += SetupGate.SessionLifetime - TimeSpan.FromSeconds(1);
        Check(g.IsSessionValid(first), "a session is still valid just before 60 minutes");
        now += TimeSpan.FromSeconds(2);
        Check(!g.IsSessionValid(first) && !g.IsSessionValid(second), "a setup session expires after 60 minutes");
        now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        var bounded = NewGate("bounded");
        var oldest = bounded.IssueSession()!;
        string newest = oldest;
        for (var i = 0; i < SetupGate.MaxSessions + 5; i++)
        {
            now += TimeSpan.FromSeconds(1);
            newest = bounded.IssueSession()!;
        }

        Check(!bounded.IsSessionValid(oldest) && bounded.IsSessionValid(newest), "the table of sessions is bounded: the oldest goes first");
        now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        var closing = NewGate("closing");
        var closingSession = closing.IssueSession()!;
        closing.Close();
        Check(!closing.Pending && !closing.IsSessionValid(closingSession) && closing.IssueSession() == null, "closing drops the sessions and no new one can be issued");
        Check(notEvaluated.IssueSession() == null && adminGate.IssueSession() == null, "a gate that is not pending never issues a session");

        var codeFolder = Path.Combine(scratch, "no-code");
        Directory.CreateDirectory(codeFolder);
        var pendingGate = new SetupGate(codeFolder);
        Check(pendingGate.Evaluate(() => false) && pendingGate.IssueSession() != null && !File.Exists(pendingGate.LegacyCodeFilePath) && Directory.GetFileSystemEntries(codeFolder).Length == 0,
            "a pending start creates no code file and writes nothing to the data root");
        File.WriteAllText(pendingGate.LegacyCodeFilePath, "stale");
        pendingGate.Evaluate(() => false);
        Check(pendingGate.Pending && !File.Exists(pendingGate.LegacyCodeFilePath), "a setup-code.txt left by an earlier version is deleted on a pending start");

        var urls = SetupGate.BuildSetupUrls(new[] { "http://0.0.0.0:27080", "http://[::]:27080" }, new[] { "192.168.1.5", "10.8.0.2" });
        Check(urls.Count == 3 && urls[0] == "http://localhost:27080/setup" && urls[1] == "http://192.168.1.5:27080/setup" && urls[2] == "http://10.8.0.2:27080/setup", "printed addresses: localhost first, then one per host IPv4, port from the listen address");
        var plainUrls = SetupGate.BuildSetupUrls(new[] { "http://127.0.0.1:5001", "http://*:5002" }, new[] { "192.168.1.5" });
        Check(plainUrls.All(u => !u.Contains("0.0.0.0") && !u.Contains('*')) && plainUrls.Contains("http://127.0.0.1:5001/setup") && plainUrls.Contains("http://localhost:5002/setup"), "no wildcard host ever appears in a printed address");

        // ---- 3b. the Dota step (path, version and items, applied at once, no administrator, no web session) ------------------
        var dotaService = NewService();
        var badDota = dotaService.SetDotaPathDuringSetup(Path.Combine(scratch, "nowhere", "dota2.exe"));
        Check(!badDota.Success && dotaService._state.DotaCosmetics.DotaPath.Length == 0, "Dota step: a path that is not a dota2.exe is refused and nothing is saved");
        Check(!dotaService.SetDotaPathDuringSetup(null).Success && !dotaService.SetDotaPathDuringSetup(string.Empty).Success && !dotaService.SetDotaPathDuringSetup("x\0y").Success, "Dota step: a missing, empty or malformed path is refused");
        Check(dotaService.SetDotaPathDuringSetup(new string('a', 521)).Message == "The path is too long." && dotaService._state.DotaCosmetics.DotaPath.Length == 0, "Dota step: a path over 520 characters is refused before any file access");
        var fakeDota = Path.Combine(scratch, "fake-dota");
        var fakeExe = Path.Combine(fakeDota, "game", "bin", "win64", "dota2.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeExe)!);
        Directory.CreateDirectory(Path.Combine(fakeDota, "game", "dota"));
        File.WriteAllText(fakeExe, "x");
        var wrongName = Path.Combine(fakeDota, "game", "bin", "win64", "other.exe");
        File.WriteAllText(wrongName, "x");
        Check(!dotaService.SetDotaPathDuringSetup(wrongName).Success, "Dota step: only dota2.exe is accepted");
        Check(!dotaService.SetDotaPathDuringSetup(fakeExe).Success, "Dota step: a dota2.exe with no pak01_dir.vpk next to it is refused");
        File.WriteAllBytes(Path.Combine(fakeDota, "game", "dota", "pak01_dir.vpk"), MinimalVpk(
            ("scripts/items", "items_game", "\"items_game\"\n{\n\t\"items\"\n\t{\n\t}\n}\n"),
            ("scripts/npc", "npc_heroes", "\"DOTAHeroes\"\n{\n\t\"npc_dota_hero_antimage\"\n\t{\n\t\t\"HeroID\"\t\"1\"\n\t}\n}\n")));
        var noVersion = dotaService.SetDotaPathDuringSetup(fakeExe);
        Check(noVersion.Success && noVersion.ClientVersion == 0 && dotaService._state.DotaCosmetics.DotaPath == fakeDota, "Dota step: a valid dota2.exe saves the folder (derived from the exe) even when steam.inf is missing; the version stays unset");
        File.WriteAllText(Path.Combine(fakeDota, "game", "dota", "steam.inf"), "ClientVersion=5000\nVersionDate=Jan 01 2026\n");
        var withVersion = dotaService.SetDotaPathDuringSetup(fakeExe);
        Check(withVersion.Success && withVersion.ClientVersion == 5000 && dotaService._state.DotaCosmetics.ClientVersion == 5000, "Dota step: the game version is detected from steam.inf when the path is added");
        var loaded = dotaService.ImportDotaCosmeticsAfterUpdate();
        Check(loaded.Success && loaded.HeroCount == 1 && dotaService._state.DotaCosmetics.LastImportError.Length == 0, "Dota step: the items load from the saved folder (same import as the admin button)");
        Directory.Delete(Path.Combine(fakeDota, "game", "dota"), recursive: true);
        Directory.CreateDirectory(Path.Combine(fakeDota, "game", "dota"));
        File.WriteAllText(Path.Combine(fakeDota, "game", "dota", "pak01_dir.vpk"), "not a vpk");
        var brokenPak = dotaService.ImportDotaCosmeticsAfterUpdate();
        Check(!brokenPak.Success && brokenPak.Message.Length > 0 && !brokenPak.Message.Contains("not a vpk"), "Dota step: a damaged pak fails the item load with a short error and never echoes file contents");

        // ---- 3c. detecting an existing Dota 2 install (no registry, no real Steam: fake folders) ----------------------------------
        var steamRoot = Path.Combine(scratch, "fake-steam");
        var libraryB = Path.Combine(scratch, "fake-library-b");
        Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps", "common"));
        Directory.CreateDirectory(Path.Combine(libraryB, "steamapps", "common", "dota 2 beta", "game", "bin", "win64"));
        File.WriteAllText(Path.Combine(libraryB, "steamapps", "common", "dota 2 beta", "game", "bin", "win64", "dota2.exe"), "x");
        File.WriteAllText(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"" + steamRoot.Replace("\\", "\\\\") + "\"\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"" + libraryB.Replace("\\", "\\\\") + "\"\n\t}\n}\n");
        var detected = DotaInstallDetector.Detect(Array.Empty<string>(), new[] { steamRoot });
        Check(detected == Path.Combine(libraryB, "steamapps", "common", "dota 2 beta") && File.Exists(DotaInstallDetector.ExePath(detected!)), "detection: a Dota 2 in a second Steam library (read from libraryfolders.vdf) is found");
        Directory.CreateDirectory(Path.Combine(libraryB, "steamapps"));
        File.WriteAllText(Path.Combine(libraryB, "steamapps", "appmanifest_570.acf"), "\"AppState\"\n{\n\t\"installdir\"\t\t\"custom folder\"\n}\n");
        var customDir = Path.Combine(libraryB, "steamapps", "common", "custom folder", "game", "bin", "win64");
        Directory.CreateDirectory(customDir);
        File.WriteAllText(Path.Combine(customDir, "dota2.exe"), "x");
        Check(DotaInstallDetector.Detect(Array.Empty<string>(), new[] { steamRoot }) == Path.Combine(libraryB, "steamapps", "common", "custom folder"), "detection: the install folder named in appmanifest_570.acf wins over the default folder name");
        var registered = Path.Combine(scratch, "registered-dota");
        Directory.CreateDirectory(Path.Combine(registered, "game", "bin", "win64"));
        File.WriteAllText(Path.Combine(registered, "game", "bin", "win64", "dota2.exe"), "x");
        Check(DotaInstallDetector.Detect(new[] { string.Empty, Path.Combine(scratch, "gone"), registered }, new[] { steamRoot }) == registered, "detection: a location Steam registered is used first; empty and missing ones are skipped");
        Check(DotaInstallDetector.Detect(Array.Empty<string>(), new[] { Path.Combine(scratch, "no-steam") }) == null && DotaInstallDetector.Detect(Array.Empty<string>(), Array.Empty<string>()) == null, "detection: nothing found => null, no exception");
        File.WriteAllText(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"), "\"libraryfolders\" { garbage \u0000 \"path\" \"Z:\\\\nowhere\" }");
        Check(DotaInstallDetector.Detect(Array.Empty<string>(), new[] { steamRoot }) == null, "detection: a damaged libraryfolders.vdf is tolerated");

        // ---- 4. rules ------------------------------------------------------------------------------------------------
        Check(SetupRules.ValidateUsername("ab") != null && SetupRules.ValidateUsername(new string('a', 33)) != null && SetupRules.ValidateUsername("bad name") != null && SetupRules.ValidateUsername("a/b") != null && SetupRules.ValidateUsername("ñandú") != null, "usernames: too short, too long, spaces, slashes and non-ASCII are refused");
        Check(SetupRules.ValidateUsername("  Good.Name_1-x ") == null && SetupRules.ValidateUsername("abc") == null && SetupRules.ValidateUsername(new string('a', 32)) == null, "usernames: 3-32 of letters, digits, dot, underscore, dash (trimmed) are accepted");
        Check(SetupRules.ValidatePassword("short", "owner") != null && SetupRules.ValidatePassword(new string('x', 129), "owner") != null && SetupRules.ValidatePassword(new string('x', 128), "owner") == null && SetupRules.ValidatePassword("zqxjkvbnmw", "owner") == null && SetupRules.ValidatePassword(null, "owner") != null, "passwords: 10-128 characters, no composition rules");
        Check(SetupRules.ValidatePassword("Owner-Owner", "owner-owner") != null, "passwords: not equal to the username (any case)");
        Check(SetupRules.ValidatePassword("Steam2026", "owner") != null && SetupRules.ValidatePassword("STEAM2026", "owner") != null && SetupRules.ValidatePassword("12345678", "owner") != null, "passwords: the old default and common ones are refused");

        Check(SetupRules.ValidatePassword(new string(' ', 10), "owner") != null && SetupRules.ValidatePassword("steam2026 ", "owner") != null && SetupRules.ValidatePassword("  Steam2026", "owner") != null && SetupRules.ValidatePassword(" STEAM2026 ", "owner") != null,
            "passwords: ten spaces and the old default padded with spaces / in other case are refused");
        Check(SetupRules.ValidatePassword("owner-name  ", "owner-name") != null && SetupRules.ValidatePassword("a b c d e f g", "owner") == null, "passwords: the username padded with spaces is refused; spaces inside a phrase are fine");
        Check(new[] { "1", "1.2.3", "1.2.3.4.5", "010.001.001.001", "256.1.1.1", "1.2.3.04", "1.2.3.", "a.b.c.d", "1.2.3.4%1", "fe80::1%2", "0x7f.0.0.1" }.All(x => !GameServerSettingsService.IsValidAdvertisedIp(x)), "advertised IP: short, padded, out-of-range and scoped forms are refused");
        Check(GameServerSettingsService.TryCanonicalAdvertisedIp(" 10.0.0.1 ", out var canonV4) && canonV4 == "10.0.0.1" && GameServerSettingsService.TryCanonicalAdvertisedIp("2001:DB8:0::1", out var canonV6) && canonV6 == "2001:db8::1"
              && GameServerSettingsService.TryCanonicalAdvertisedIp("AUTO", out var canonAuto) && canonAuto == "auto" && GameServerSettingsService.TryCanonicalAdvertisedIp("", out var canonEmpty) && canonEmpty == "", "advertised IP: valid forms are accepted in canonical text");

        Check(new[] { new string('\u200B', 10), new string('\uFEFF', 10), "steam2026\u200B", "\u200Bsteam2026\u00A0", "\u3000\u3000\u3000\u3000\u3000\u2028\u2028\u2028\u2028\u2028" }.All(x => SetupRules.ValidatePassword(x, "owner") != null),
            "passwords: only invisible characters, or the old default with invisible characters, are refused");
        Check(SetupRules.ValidatePassword("ow\u200Bner" + new string('\u200B', 6), "owner") != null && SetupRules.ValidatePassword("correct\u200B horse", "owner") == null, "passwords: the username hidden behind zero-width characters is refused; a normal phrase is accepted");
        var digitSets = new[] { "\u0661.\u0662.\u0663.\u0664", "\uFF11.\uFF12.\uFF13.\uFF14", "\u0967.\u0968.\u0969.\u096A", "1.2.3.\u0664", "\u09E7\u09E7.0.0.1" };
        Check(digitSets.All(x => !GameServerSettingsService.IsValidAdvertisedIp(x)), "advertised IP: Arabic-Indic, full-width, Devanagari and other Unicode digits are refused in IPv4");
        Check(new[] { "\u0662001:db8::1", "2001:db8::\uFF11", "\u0661::\u0661" }.All(x => !GameServerSettingsService.IsValidAdvertisedIp(x)), "advertised IP: Unicode digits are refused in IPv6");
        Check(new[] { "::", "::ffff:1.2.3.4", "::FFFF:10.0.0.1", "0:0:0:0:0:ffff:a00:1" }.All(x => !GameServerSettingsService.IsValidAdvertisedIp(x)) && GameServerSettingsService.IsValidAdvertisedIp("::1"), "advertised IP: the unspecified and IPv4-mapped IPv6 addresses are refused");
        var legacyScratch = SetupSelfCheck.NewScratch("legacy-ip");
        var legacySettings = NewSettings(legacyScratch, new Dictionary<string, string?> { ["Server:AdvertisedIp"] = "1.2.3" });
        var keepLegacy = legacySettings.Apply(legacySettings.Current with { DedicatedEnabled = false });
        var changeLegacy = legacySettings.Apply(legacySettings.Current with { AdvertisedServerIp = "1.2" });
        var fixLegacy = legacySettings.Apply(legacySettings.Current with { AdvertisedServerIp = "10.0.0.9" });
        Check(keepLegacy.Success && keepLegacy.Settings.AdvertisedServerIp == "1.2.3" && !keepLegacy.Settings.DedicatedEnabled, "an invalid legacy advertised IP can be kept unchanged while another setting is saved");
        Check(!changeLegacy.Success && fixLegacy.Success && fixLegacy.Settings.AdvertisedServerIp == "10.0.0.9", "...but a changed value is validated again, and a valid one replaces it");
        Check(!legacySettings.Apply(legacySettings.Current with { DedicatedBindIp = "\u0661.\u0662.\u0663.\u0664" }).Success, "the dedicated bind IP also refuses Unicode digits");

        // ---- 5. atomic apply -----------------------------------------------------------------------------------------
        (SteamApiStateService Service, SetupGate Gate, GameServerSettingsService Settings, string Folder, string Session) Pending(string name, IDictionary<string, string?>? config = null)
        {
            var folder = Path.Combine(scratch, name);
            Directory.CreateDirectory(folder);
            var service = NewService();
            var gate = new SetupGate(folder);
            gate.Evaluate(service.HasAdminAccount);
            service.AttachSetupGate(gate);
            var settings = NewSettings(folder, config);
            var session = gate.IssueSession()!;
            return (service, gate, settings, folder, session);
        }

        FirstRunFinishRequest Req(string session, string username = "owner", string password = StrongPassword, bool network = false, string advertised = "") => new()
        {
            SessionId = session, Username = username, Password = password, Confirm = password, NetworkChanged = network, AdvertisedIp = advertised, RemoteIp = "10.0.0.1"
        };

        FirstRunFinishResult Finish(SteamApiStateService s, GameServerSettingsService settings, SetupGate gate, FirstRunFinishRequest request) =>
            s.FinishFirstRunSetupAsync(request, settings, gate).GetAwaiter().GetResult();

        bool NothingCreated(SteamApiStateService s, SetupGate gate) =>
            s._state.WebAccounts.Count == 0 && s._state.Users.Count == 0 && s._sessions.Count == 0 && s._state.ActiveWebSteamId == 0 && gate.Pending;

        var bad1 = Pending("bad-input");
        var r = Finish(bad1.Service, bad1.Settings, bad1.Gate, Req(bad1.Session, network: true, advertised: "999.1.1.1"));
        Check(r.Outcome == FirstRunFinishOutcome.Invalid && r.Field == "network" && NothingCreated(bad1.Service, bad1.Gate) && !File.Exists(Path.Combine(bad1.Folder, "appsettings.json")), "an invalid advertised IP => nothing created, settings file untouched");
        r = Finish(bad1.Service, bad1.Settings, bad1.Gate, Req(bad1.Session, username: "x"));
        Check(r.Outcome == FirstRunFinishOutcome.Invalid && r.Field == "username" && NothingCreated(bad1.Service, bad1.Gate), "a bad username is refused");
        r = Finish(bad1.Service, bad1.Settings, bad1.Gate, Req(bad1.Session, password: "short"));
        Check(r.Outcome == FirstRunFinishOutcome.Invalid && r.Field == "password" && NothingCreated(bad1.Service, bad1.Gate), "a bad password is refused");
        var mismatch = Req(bad1.Session);
        r = Finish(bad1.Service, bad1.Settings, bad1.Gate, new FirstRunFinishRequest { SessionId = mismatch.SessionId, Username = "owner", Password = StrongPassword, Confirm = StrongPassword + "x" });
        Check(r.Outcome == FirstRunFinishOutcome.Invalid && r.Field == "confirm" && NothingCreated(bad1.Service, bad1.Gate), "a different confirmation is refused");
        r = Finish(bad1.Service, bad1.Settings, bad1.Gate, Req("not-the-session"));
        Check(r.Outcome == FirstRunFinishOutcome.SessionEnded && NothingCreated(bad1.Service, bad1.Gate), "a wrong setup session is refused");

        var takenFolder = Path.Combine(scratch, "taken");
        Directory.CreateDirectory(takenFolder);
        var takenService = NewService();
        // A restored database can hold a non-admin account of that name; the wizard must not touch it.
        takenService._state.WebAccounts["owner"] = new ApiWebAccount { Username = "Owner", PasswordHash = "x", SteamId = Individual(1000) };
        var takenGate = new SetupGate(takenFolder);
        takenGate.Evaluate(takenService.HasAdminAccount);
        takenService.AttachSetupGate(takenGate);
        var takenSession = takenGate.IssueSession()!;
        r = Finish(takenService, NewSettings(takenFolder), takenGate, Req(takenSession, username: "OWNER"));
        Check(r.Outcome == FirstRunFinishOutcome.Invalid && r.Field == "username" && takenGate.Pending && takenService._state.WebAccounts.Count == 1 && !takenService._state.WebAccounts["owner"].IsAdmin,
            "a username clash with an existing non-admin account is refused and that account is left as it is");

        var failWrite = Pending("fail-write");
        Directory.CreateDirectory(Path.Combine(failWrite.Folder, "appsettings.json")); // a folder where the file should be: the write fails
        var beforeNet = failWrite.Settings.Current;
        r = Finish(failWrite.Service, failWrite.Settings, failWrite.Gate, Req(failWrite.Session, network: true, advertised: "10.1.1.1"));
        Check(r.Outcome == FirstRunFinishOutcome.Failed && r.Field == "network" && NothingCreated(failWrite.Service, failWrite.Gate) && failWrite.Settings.Current == beforeNet, "a failing settings write => clean error, no admin, settings unchanged");

        Check(!File.Exists(Path.Combine(failWrite.Folder, "appsettings.json.tmp")), "a failed settings write leaves no appsettings.json.tmp behind");

        var failFlush = Pending("fail-flush");
        var originalSettings = Encoding.UTF8.GetBytes("{\r\n   \"Logging\":   { \"X\": 1 },\t\"Server\": {\"AdvertisedIp\":\"\"}\r\n}\r\n");
        File.WriteAllBytes(Path.Combine(failFlush.Folder, "appsettings.json"), originalSettings);
        failFlush.Service.SetupFlushOverride = () => throw new IOException("disk full");
        var flushBefore = failFlush.Settings.Current;
        r = Finish(failFlush.Service, failFlush.Settings, failFlush.Gate, Req(failFlush.Session, network: true, advertised: "10.2.2.2"));
        Check(r.Outcome == FirstRunFinishOutcome.Failed && NothingCreated(failFlush.Service, failFlush.Gate), "a failing flush => no admin, no session, no active web user, still pending");
        Check(failFlush.Settings.Current == flushBefore && failFlush.Gate.IsSessionValid(failFlush.Session), "...and the settings are put back; the wizard can be retried with the same session");
        Check(File.ReadAllBytes(Path.Combine(failFlush.Folder, "appsettings.json")).AsSpan().SequenceEqual(originalSettings) && !File.Exists(Path.Combine(failFlush.Folder, "appsettings.json.tmp")), "...and appsettings.json has its exact original bytes again, with no .tmp left");
        failFlush.Service.SetupFlushOverride = () => { };
        r = Finish(failFlush.Service, failFlush.Settings, failFlush.Gate, Req(failFlush.Session, network: true, advertised: "10.2.2.2"));
        Check(r.Outcome == FirstRunFinishOutcome.Done, "...and the retry then succeeds");

        var good = Pending("good", new Dictionary<string, string?> { ["Server:AdvertisedIp"] = "192.168.9.9", ["GameCoordinator:Dota:Dedicated:Enabled"] = "false", ["GameCoordinator:Dota:Dedicated:PortStart"] = "30000" });
        Check(good.Settings.Current.AdvertisedServerIp == "192.168.9.9" && !good.Settings.Current.DedicatedEnabled && good.Settings.Current.DedicatedPortStart == 30000, "the network step starts from the current configuration");
        var codeFile = good.Gate.LegacyCodeFilePath;
        r = Finish(good.Service, good.Settings, good.Gate, Req(good.Session, network: true, advertised: "10.3.3.3"));
        var account = good.Service._state.WebAccounts.GetValueOrDefault("owner");
        var goodToken = r.AccessToken;
        Check(r.Outcome == FirstRunFinishOutcome.Done && account != null && account.IsAdmin, "a valid request creates the administrator");
        Check(account != null && good.Service._state.Users[account.SteamId].AccountId == 1000, "...with AccountId 1000 on an empty database");
        Check(account != null && VerifyPassword(StrongPassword, account.PasswordHash) && !VerifyPassword("wrong password!", account.PasswordHash), "...whose password hash verifies");
        Check(good.Service.IsWebAdmin(r.AccessToken) && account != null && good.Service._state.ActiveWebSteamId == account.SteamId, "...logged in with a valid session and set as the active web user");
        Check(!good.Gate.Pending && !File.Exists(codeFile) && !good.Gate.IsSessionValid(good.Session), "...the gate is closed, no code file exists, the setup session gone");
        Check(good.Settings.Current.AdvertisedServerIp == "10.3.3.3" && !good.Settings.Current.DedicatedEnabled && good.Settings.Current.DedicatedPortStart == 30000 && File.ReadAllText(Path.Combine(good.Folder, "appsettings.json")).Contains("10.3.3.3"), "...and only the advertised IP changed and was written: the dedicated settings (here disabled, port 30000) were left as they were");
        Check(good.Service.RegisterWeb("again", "pw", "10.0.0.1") is { IsAdmin: false }, "...after which registration works but never makes an admin");

        var skipped = Pending("skipped");
        r = Finish(skipped.Service, skipped.Settings, skipped.Gate, Req(skipped.Session));
        Check(r.Outcome == FirstRunFinishOutcome.Done && !File.Exists(Path.Combine(skipped.Folder, "appsettings.json")), "skipping the network step writes nothing (no settings file)");
        var unchanged = Pending("unchanged");
        r = Finish(unchanged.Service, unchanged.Settings, unchanged.Gate, Req(unchanged.Session, network: true, advertised: unchanged.Settings.Current.AdvertisedServerIp));
        Check(r.Outcome == FirstRunFinishOutcome.Done && !File.Exists(Path.Combine(unchanged.Folder, "appsettings.json")), "the network step with the current IP unchanged does not write the settings file");
        var defaults = Pending("defaults");
        var defaultsBefore = defaults.Settings.Current;
        r = Finish(defaults.Service, defaults.Settings, defaults.Gate, Req(defaults.Session, network: true, advertised: "10.5.5.5"));
        Check(r.Outcome == FirstRunFinishOutcome.Done && defaults.Settings.Current.AdvertisedServerIp == "10.5.5.5" && defaults.Settings.Current.DedicatedEnabled && defaults.Settings.Current == defaultsBefore with { AdvertisedServerIp = "10.5.5.5" }, "setup never changes DedicatedEnabled or any dedicated setting: with the defaults it stays enabled and only the advertised IP differs");

        // ---- 6. lock after completion, concurrency, replay ------------------------------------------------------------
        r = Finish(good.Service, good.Settings, good.Gate, Req(good.Session, username: "second"));
        Check(r.Outcome == FirstRunFinishOutcome.Gone && good.Service._state.WebAccounts.Count == 2 && !good.Service._state.WebAccounts.ContainsKey("second"), "a second Finish is refused (404) and creates nothing; the old setup session no longer works");

        var race = Pending("race");
        var raceTasks = new[]
        {
            race.Service.FinishFirstRunSetupAsync(Req(race.Session, username: "alpha", network: true, advertised: "10.4.4.1"), race.Settings, race.Gate),
            race.Service.FinishFirstRunSetupAsync(Req(race.Session, username: "bravo", network: true, advertised: "10.4.4.2"), race.Settings, race.Gate)
        };
        var raceResults = Task.WhenAll(raceTasks).GetAwaiter().GetResult();
        var winner = raceResults.Select((x, i) => (x, i)).First(p => p.x.Outcome == FirstRunFinishOutcome.Done).i == 0 ? "alpha" : "bravo";
        var winnerIp = winner == "alpha" ? "10.4.4.1" : "10.4.4.2";
        Check(raceResults.Count(x => x.Outcome == FirstRunFinishOutcome.Done) == 1 && raceResults.Count(x => x.Outcome == FirstRunFinishOutcome.Gone) == 1, "two concurrent Finish calls: exactly one succeeds, the other is Gone");
        Check(race.Service._state.WebAccounts.Count == 1 && race.Service._state.WebAccounts.ContainsKey(winner) && race.Settings.Current.AdvertisedServerIp == winnerIp, "...and the data and settings are the winner's");

        // ---- 7. the last administrator -----------------------------------------------------------------------------------
        var steamIdOwner = good.Service._state.WebAccounts["owner"].SteamId;
        Check(!good.Service.AdminDeleteUser(goodToken, steamIdOwner) && good.Service._state.WebAccounts.ContainsKey("owner"), "the last administrator cannot be deleted");
        Check(!good.Service.AdminSetAdmin(goodToken, steamIdOwner, false) && good.Service._state.WebAccounts["owner"].IsAdmin, "the last administrator cannot be demoted");

        write(failures == 0 ? "Setup self-check passed." : $"Setup self-check FAILED ({failures}).");
        return failures == 0;

        static ulong Individual(uint accountId) => SteamIdAllocator.IndividualSteamId(accountId);

        // A version 1 VPK directory whose .txt files are stored in the preload area (no archive parts): the smallest pak the importer reads.
        static byte[] MinimalVpk(params (string Directory, string Name, string Text)[] files)
        {
            using var tree = new MemoryStream();
            void Str(string value) { tree.Write(Encoding.UTF8.GetBytes(value)); tree.WriteByte(0); }
            Str("txt");
            foreach (var (directory, name, text) in files)
            {
                var body = Encoding.UTF8.GetBytes(text);
                Str(directory);
                Str(name);
                tree.Write(BitConverter.GetBytes(0u));
                tree.Write(BitConverter.GetBytes((ushort)body.Length));
                tree.Write(BitConverter.GetBytes((ushort)0x7FFF));
                tree.Write(BitConverter.GetBytes(0u));
                tree.Write(BitConverter.GetBytes(0u));
                tree.Write(BitConverter.GetBytes((ushort)0xFFFF));
                tree.Write(body);
                tree.WriteByte(0); // end of the files of this directory
            }

            tree.WriteByte(0); // end of the directories
            tree.WriteByte(0); // end of the extensions
            using var vpk = new MemoryStream();
            vpk.Write(BitConverter.GetBytes(0x55AA1234u));
            vpk.Write(BitConverter.GetBytes(1u));
            vpk.Write(BitConverter.GetBytes((uint)tree.Length));
            vpk.Write(tree.ToArray());
            return vpk.ToArray();
        }
    }
}
