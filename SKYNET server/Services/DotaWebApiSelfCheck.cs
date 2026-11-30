using System.Text.Json;
using Microsoft.Extensions.FileProviders;

namespace SKYNET_server.Services;

/// <summary>Self-check of DotaWebApi on a temporary dota.db: response shapes, error bodies, limits and stale team references. Starts no server.</summary>
public static class DotaWebApiSelfCheck
{
    private const string Base = "https://www.example.invalid/webapi/";
    private const string Players = Base + "IDOTA2Fantasy/GetPlayerInfos/v001";
    private const string Teams = Base + "IDOTA2Teams/GetTeamInfos/v0002";
    private const string Logo = "12063802382830578945";   // above 2^53: must survive as a string

    public static bool Run(Action<string> write)
    {
        var root = Path.Combine(Path.GetTempPath(), "skynet-webapi-selfcheck", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var failures = 0;
        void Check(bool ok, string what)
        {
            if (!ok) failures++;
            write((ok ? "ok   " : "FAIL ") + what);
        }

        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Data:Root"] = root }).Build();
            var db = new DotaDB(new Env(root), config);
            db.UpsertTeam("1000000", "Alpha", "ALP",
                "{\"logo\":\"" + Logo + "\",\"baseLogo\":\"5\",\"bannerLogo\":\"6\",\"sponsorLogo\":\"7\",\"countryCode\":\"jo\",\"url\":\"u\",\"wins\":3,\"losses\":1,\"abbreviation\":\"alp\",\"region\":2}");
            db.AddTeamMember("1000000", 2000, 0);
            db.AddTeamMember("1000000", 1000, 1);
            db.UpsertPlayerInfo(1000, "Miracle", "jo", 4, "1000000", "spons", "Real One");
            db.UpsertPlayerInfo(3000, "Solo", "us", 2, "", "", "");
            db.UpsertPlayerInfo(4000, "Kicked", "us", 1, "1000000", "", "");   // stale: not a member
            db.UpsertPlayerInfo(5000, "Ghost", "us", 1, "55", "", "");         // stale: team does not exist

            string Get(string url) => DotaWebApi.Handle(url, db) ?? "<404>";
            static List<string> Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).ToList();
            static bool Same(IEnumerable<string> a, string b) => string.Join(",", a) == b;

            // GetPlayerInfos: order, duplicates, unknown id, success flag
            using (var d = JsonDocument.Parse(Get(Players + "?account_ids=3000,%209999,3000&timestamp=1")))
            {
                var list = d.RootElement.GetProperty("player_infos");
                Check(list.GetArrayLength() == 3 && list[1].ValueKind == JsonValueKind.Array && list[1].GetArrayLength() == 0 && d.RootElement.GetProperty("success").GetBoolean()
                    && Same(Keys(d.RootElement), "player_infos,success"), "GetPlayerInfos keeps order and duplicates, unknown id is [], success true (spaces trimmed)");
                Check(Same(Keys(list[0]), "account_id,name,country_code,fantasy_role,team_id,sponsor,total_earnings,has_played_in_international")
                    && list[0].GetProperty("team_id").GetInt32() == 0 && list[0].GetProperty("name").GetString() == "Solo" && list[0].GetProperty("account_id").GetUInt32() == 3000,
                    "player without team has the 8 real keys and team_id 0");
            }

            using (var d = JsonDocument.Parse(Get(Players + "?account_ids=1000,4000,5000")))
            {
                var list = d.RootElement.GetProperty("player_infos");
                Check(Same(Keys(list[0]), "account_id,name,country_code,fantasy_role,team_id,team_name,team_tag,sponsor,real_name,total_earnings,team_abbreviation,has_played_in_international")
                    && list[0].GetProperty("team_id").GetInt32() == 1000000 && list[0].GetProperty("team_name").GetString() == "Alpha" && list[0].GetProperty("team_abbreviation").GetString() == "alp",
                    "player of an existing team carries the team fields in the real order");
                Check(list[1].GetProperty("team_id").GetInt32() == 0 && !list[1].TryGetProperty("team_name", out _)
                    && list[2].GetProperty("team_id").GetInt32() == 0 && !list[2].TryGetProperty("team_tag", out _),
                    "stale team reference (not a member / team gone) gives team_id 0 and no team fields");
            }

            // errors and limits
            Check(Get(Players) == "null" && Get(Teams) == "null", "missing parameter -> null");
            Check(Get(Players + "?account_ids=") == "{\"success\":false,\"message\":\"Missing account_ids\"}" && Get(Teams + "?team_ids=") == "{\"success\":false,\"message\":\"Missing team_ids\"}", "empty parameter -> Missing ...");
            foreach (var bad in new[] { "abc", "0", "-1", "4294967296", "1,,2", "3000,abc", "3000," })
                Check(Get(Players + "?account_ids=" + bad) == "{\"success\":false,\"message\":\"Invalid account_ids\"}" && Get(Teams + "?team_ids=" + bad) == "{\"success\":false,\"message\":\"Invalid team_ids\"}", "invalid ids '" + bad + "' -> Invalid ...");
            Check(Get(Players + "?account_ids=4294967295").Contains("[[]]"), "4294967295 is a valid account id");
            var hundred = string.Join(",", Enumerable.Range(1, 100)); var many = string.Join(",", Enumerable.Range(1, 101));
            Check(Get(Players + "?account_ids=" + hundred).StartsWith("{\"player_infos\"") && Get(Players + "?account_ids=" + many).StartsWith("{\"success\":false,\"message\":\"Invalid account_ids - too many")
                && Get(Teams + "?team_ids=" + hundred).StartsWith("{\"teams\"") && Get(Teams + "?team_ids=" + many).StartsWith("{\"success\":false"), "100 ids ok, 101 rejected");
            Check(Get(Players + "?account_ids=" + new string('1', 2000)).Contains("too long"), "over-long parameter rejected");

            // GetTeamInfos
            using (var d = JsonDocument.Parse(Get(Teams + "?team_ids=1000000,999999999,1")))
            {
                var teams = d.RootElement.GetProperty("teams"); var t = teams[0];
                Check(teams.GetArrayLength() == 3 && teams[1].GetArrayLength() == 0 && teams[2].GetArrayLength() == 0 && Same(Keys(d.RootElement), "teams"), "GetTeamInfos: unknown ids are [], no success key");
                Check(Same(Keys(t), "members,team_id,name,tag,time_created,pro,ugc_logo,ugc_base_logo,ugc_banner_logo,ugc_sponsor_logo,country_code,url,wins,losses,games_played_total,games_played_matchmaking,region,abbreviation"), "team has the 18 real keys in order");
                Check(t.GetProperty("ugc_logo").ValueKind == JsonValueKind.String && t.GetProperty("ugc_logo").GetString() == Logo && t.GetProperty("ugc_base_logo").GetString() == "5", "ugc handles are strings without precision loss");
                Check(t.GetProperty("pro").GetBoolean() && t.GetProperty("time_created").GetInt64() > 1000000000 && t.GetProperty("wins").GetInt32() == 3, "pro true, time_created and counters are numbers");
                var m = t.GetProperty("members");
                Check(m.GetArrayLength() == 2 && m[0].GetProperty("account_id").GetUInt32() == 1000 && m[0].GetProperty("admin").GetBoolean() && m[0].GetProperty("pro_name").GetString() == "Miracle"
                    && m[0].GetProperty("role").GetInt32() == 4 && m[0].GetProperty("real_name").GetString() == "Real One" && m[0].GetProperty("time_joined").GetInt64() > 1000000000
                    && Same(Keys(m[0]), "account_id,time_joined,admin,pro_name,role,real_name"), "members sorted by account id with names from the saved info");
                Check(m[1].GetProperty("account_id").GetUInt32() == 2000 && !m[1].GetProperty("admin").GetBoolean() && m[1].GetProperty("pro_name").GetString() == "" && m[1].GetProperty("role").GetInt32() == 0,
                    "member without saved info is listed with empty names");
            }

            // singular endpoints and the pro list
            using (var d = JsonDocument.Parse(Get(Base + "IDOTA2Fantasy/GetPlayerInfo/v001?account_id=1000")))
                Check(d.RootElement.GetProperty("account_id").GetUInt32() == 1000 && !d.RootElement.TryGetProperty("player_infos", out _), "GetPlayerInfo returns the bare object");
            Check(Get(Base + "IDOTA2Fantasy/GetPlayerInfo/v001?account_id=77") == "{\"name\":\"\"}" && Get(Base + "IDOTA2Fantasy/GetPlayerInfo/v001") == "null", "GetPlayerInfo unknown -> {name:\"\"}, missing -> null");
            using (var d = JsonDocument.Parse(Get(Base + "IDOTA2Teams/GetSingleTeamInfo/v0002?team_id=1000000")))
                Check(d.RootElement.GetProperty("name").GetString() == "Alpha" && d.RootElement.GetProperty("ugc_logo").GetString() == Logo, "GetSingleTeamInfo returns the bare team");
            Check(Get(Base + "IDOTA2Teams/GetSingleTeamInfo/v0002?team_id=5") == "null" && Get(Base + "IDOTA2Teams/GetSingleTeamInfo/v0002") == "null", "GetSingleTeamInfo unknown or missing -> null");
            using (var d = JsonDocument.Parse(Get(Base + "IDOTA2Fantasy/GetProPlayerInfo/v001")))
            {
                var list = d.RootElement.GetProperty("player_infos");
                Check(Same(Keys(d.RootElement), "player_infos") && list.GetArrayLength() == 1 && list[0].GetProperty("account_id").GetUInt32() == 1000, "GetProPlayerInfo lists only saved players of an existing team, without success key");
            }

            // path handling
            Check(Get("https://x.invalid//webapi//idota2fantasy//GETPLAYERINFOS/v001?account_ids=3000").StartsWith("{\"player_infos\""), "double slashes and case are tolerated, host ignored");
            Check(Get(Base + "IDOTA2Guild/GetGuildSummary/v001") == "<404>" && Get("https://x.invalid/other/IDOTA2Fantasy/GetPlayerInfos/v001") == "<404>" && Get("not a url") == "<404>"
                && Get("https://x.invalid/x?u=/webapi/IDOTA2Fantasy/GetPlayerInfos/v001?account_ids=1") == "<404>", "unserved paths (also a /webapi/ text in the query only) -> null (404)");
        }
        catch (Exception ex)
        {
            failures++;
            write("FAIL exception: " + ex);
        }
        finally
        {
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, true); } catch { }
        }

        write(failures == 0 ? "web API self-check ok" : "web API self-check FAILED (" + failures + ")");
        return failures == 0;
    }

    private sealed class Env : IHostEnvironment
    {
        public Env(string root) { ContentRootPath = root; ContentRootFileProvider = new PhysicalFileProvider(root); }
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "SKYNET server";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }
}
