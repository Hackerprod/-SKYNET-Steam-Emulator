namespace SKYNET_server.Services.Updates;

/// <summary>`--verify-updates`, part 2: which record of the installed copy is believed (see <see cref="GameUpdateService.Evaluate"/>) and what the depot comparison says.</summary>
public static partial class GameUpdateSelfCheck
{
    private const string StaleInnerFixture = "appmanifest_570_inner_stale.acf";

    // steamcmd's file as the field case left it, with the three stale depots brought to what Steam published
    private static string CurrentInner() => File.ReadAllText(FixturePath(StaleInnerFixture)).Replace("3281666953747398678", "2413546771360826515")
        .Replace("443355196242674265", "4237566417662607732").Replace("8076990874796642953", "4953154169869189936");

    private static string AppInfo(ulong build, params (string Id, string Gid)[] depots) =>
        "Steam Console Client\n\"570\"\n{\n\t\"depots\"\n\t{\n" + string.Concat(depots.Select(d => $"\t\t\"{d.Id}\"\n\t\t{{\n\t\t\t\"manifests\"\n\t\t\t{{\n\t\t\t\t\"public\"\n\t\t\t\t{{\n\t\t\t\t\t\"gid\"\t\t\"{d.Gid}\"\n\t\t\t\t}}\n\t\t\t}}\n\t\t}}\n"))
        + $"\t\t\"branches\"\n\t\t{{\n\t\t\t\"public\"\n\t\t\t{{\n\t\t\t\t\"buildid\"\t\t\"{build}\"\n\t\t\t\t\"timeupdated\"\t\t\"1796354022\"\n\t\t\t}}\n\t\t}}\n\t}}\n}}\n";

    private static void RunCheckWith(Rig rig, string appInfo)
    {
        rig.Service.StartCheck(570);
        rig.Wait(() => rig.Runner.Started);
        rig.Runner.Lines(appInfo.Split('\n'));
        rig.Runner.Finish();
        rig.Idle();
        rig.Runner.Requests.Clear();
    }

    private static void RunTruth(string work, Action<bool, string> check)
    {
        var real = File.ReadAllText(FixturePath("app_info_print_570.txt"));
        var stale = File.ReadAllText(FixturePath(StaleInnerFixture));

        // the pure comparison
        var snapshot = new Dictionary<string, string> { ["1"] = "10", ["2"] = "20", ["3"] = "30" };
        check(DepotTruth.Compare(new Dictionary<string, string> { ["1"] = "10", ["2"] = "20" }, snapshot).Verdict == DepotVerdict.Complete
              && DepotTruth.Compare(new Dictionary<string, string> { ["1"] = "10", ["2"] = "21", ["3"] = "99" }, snapshot) is { Verdict: DepotVerdict.Incomplete, StaleIds: { Count: 2 } } two && two.StaleIds[0] == "2" && two.StaleIds[1] == "3",
            "compare: current depots are complete (a required depot missing from the acf is not looked for); stale ones are listed");
        check(DepotTruth.Compare(new Dictionary<string, string> { ["1"] = "10" }, null).Verdict == DepotVerdict.Unknown
              && DepotTruth.Compare(new Dictionary<string, string> { ["9"] = "1" }, snapshot).Verdict == DepotVerdict.Unknown
              && DepotTruth.Compare(new Dictionary<string, string>(), snapshot).Verdict == DepotVerdict.Unknown
              && DepotTruth.Compare(new Dictionary<string, string> { ["1"] = "10", ["9"] = "1" }, snapshot).Verdict == DepotVerdict.Complete,
            "compare: no snapshot or nothing comparable is unknown; a depot of the acf that Steam does not publish is ignored");

        // the field case: steamcmd's file says the current build while three depots are old
        var field = new Rig(work, "truth-field", withOuter: false);
        File.WriteAllText(field.InnerAcf, stale);
        field.Service.TryResolveApp(570, out var app, out _);
        check(field.Service.Evaluate(app) is { Used: { BuildId: 27133699, Source: "inner" }, SteamWritten: false, Depots.Verdict: DepotVerdict.Unknown, Publishable: null } && field.Service.PublishableSteamState(app, "27133699") == null,
            "trust: steamcmd's file with no snapshot of its build is unknown and publishes nothing");
        RunCheckWith(field, real);
        var seen = field.Service.Evaluate(app);
        check(seen.Depots.Verdict == DepotVerdict.Incomplete && string.Join(",", seen.Depots.StaleIds) == "373301,381453,381455" && seen.Publishable == null && field.Service.PublishableSteamState(app, "27133699") == null,
            "trust: after a check the field case is incomplete with exactly depots 373301, 381453 and 381455, and publishes nothing");
        File.WriteAllText(field.InnerAcf, CurrentInner());
        check(field.Service.Evaluate(app) is { Depots.Verdict: DepotVerdict.Complete, Publishable.BuildId: 27133699 } && field.Service.PublishableSteamState(app, "27133699")?.Depots.Count == 9 && field.Service.PublishableSteamState(app, "27133700") == null,
            "trust: steamcmd's file whose depots all match Steam's is complete and published, and only as the served build");

        // history by build: a newer build published later does not make the earlier snapshot unknown
        RunCheckWith(field, AppInfo(27140000, ("373301", "7"), ("373303", "8")));
        check(field.Store.Load(570).DepotHistory.Count == 2 && field.Service.Evaluate(app).Depots.Verdict == DepotVerdict.Complete && field.Service.GetSnapshot(570).Latest == 27140000,
            "history: a newer build seen later keeps the snapshot of the installed build, so a healthy copy is not unknown");

        // hostile snapshots are not recorded, so the verdict stays unknown
        var hostile = new Rig(work, "truth-hostile", withOuter: false);
        File.WriteAllText(hostile.InnerAcf, stale);
        RunCheckWith(hostile, real.Replace("2413546771360826515", "24135x6771360826515"));
        var overlong = AppInfo(27133699, ("373301", new string('7', 21)));
        var seventy = AppInfo(27133699, Enumerable.Range(1, 70).Select(i => ((373300 + i).ToString(), "5")).ToArray());
        RunCheckWith(hostile, overlong);
        RunCheckWith(hostile, seventy);
        check(hostile.Store.Load(570).DepotHistory.Count == 0 && hostile.Service.TryResolveApp(570, out var hostileApp, out _) && hostile.Service.Evaluate(hostileApp).Depots.Verdict == DepotVerdict.Unknown, "history: a non-decimal gid, an over-long one and 70 depots are refused whole, the verdict stays unknown");
        RunCheckWith(hostile, AppInfo(27133699, ("373301", "5"), ("overridescddb", "1")));
        check(hostile.Store.Load(570).DepotsOf(27133699) is { Count: 1 }, "history: a key that is not a depot is skipped");

        // a Steam-written library file
        var lib = new Rig(work, "truth-lib");
        lib.Service.TryResolveApp(570, out var libApp, out _);
        File.WriteAllText(lib.InnerAcf, stale);
        var libTruth = lib.Service.Evaluate(libApp);
        check(libTruth is { SteamWritten: true, Used: { BuildId: 27133699, Source: "outer" }, Inner: 27133699, Outer: 27133699 } && lib.Service.PublishableSteamState(libApp, "27133699")?.BuildId == 27133699,
            "trust: a clean library file not older than steamcmd's is trusted without a comparison and published, even when steamcmd's own file is stale");
        var outerText = File.ReadAllText(lib.OuterAcf);
        File.WriteAllText(lib.OuterAcf, outerText.Replace("\"installdir\"\t\t\"dota 2 beta\"", "\"installdir\"\t\t\"other game\""));
        check(lib.Service.Evaluate(libApp) is { SteamWritten: false, Used.Source: "inner" } && lib.Service.PublishableSteamState(libApp, "27133699") == null, "trust: a library file whose installdir is another folder is rejected");
        File.WriteAllText(lib.OuterAcf, outerText.Replace("27133699", "27105673"));
        check(lib.Service.Evaluate(libApp) is { SteamWritten: false, Used: { BuildId: 27133699, Source: "inner" } }, "trust: a library file older than steamcmd's is not trusted and steamcmd's build stays in use");
        File.WriteAllText(lib.OuterAcf, outerText.Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"1026\""));
        check(lib.Service.Evaluate(libApp).SteamWritten == false, "trust: a library file in the middle of an update (StateFlags 1026) is rejected");
        File.WriteAllText(lib.OuterAcf, outerText.Replace("27133699", "27219811"));
        check(lib.Service.Evaluate(libApp) is { SteamWritten: true, Used: { BuildId: 27219811, Source: "outer" } } && lib.Service.GetSnapshot(570) is { InstalledUsed: 27219811, InstalledUsedSource: "outer" }
              && lib.Service.PublishableSteamState(libApp, "27219811")?.BuildId == 27219811 && lib.Service.PublishableSteamState(libApp, "27133699") == null,
            "trust: a library file newer than steamcmd's becomes the build in use and the published one");
        File.WriteAllBytes(lib.OuterAcf, new byte[2 * 1024 * 1024]);
        check(lib.Service.Evaluate(libApp).SteamWritten == false, "trust: a library file over the size limit is ignored");
        File.WriteAllText(lib.OuterAcf, outerText);

        // written after the last steamcmd run: the guard
        var state = lib.Store.Load(570);
        state.LastRunUtc = DateTime.UtcNow.AddHours(1);
        lib.Store.Save(state);
        check(lib.Service.Evaluate(libApp).SteamWritten == false, "trust: a library file written before the last steamcmd run is not confirmed");
        File.SetLastWriteTimeUtc(lib.OuterAcf, DateTime.UtcNow.AddHours(2));
        check(lib.Service.Evaluate(libApp).SteamWritten, "trust: the same file written after the last steamcmd run is trusted again");
    }
}
