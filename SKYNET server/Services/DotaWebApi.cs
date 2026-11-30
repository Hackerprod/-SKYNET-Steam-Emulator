using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace SKYNET_server.Services;

/// <summary>
/// Answers the Valve web API calls (URLs under /webapi/) that the game client makes through ISteamHTTP for official player and team
/// information, from the player-info and team tables of dota.db (the same data the GC writes). The response shapes follow what the real web
/// API returns: lists keep the order and duplicates of the request, an unknown id is an empty array element, errors are small
/// {"success":false,"message":...} objects and a missing parameter is the JSON literal null. The host of the URL is ignored and the path is
/// matched case-insensitively after collapsing repeated slashes. Handle returns null for a path this class does not serve.
/// </summary>
public static class DotaWebApi
{
    private const int MaxIds = 100;
    private const int MaxParameterLength = 1024;

    public static string? Handle(string? url, DotaDB db)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var path = CollapseSlashes(uri.AbsolutePath);
        const string prefix = "/webapi/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var route = path[prefix.Length..].TrimEnd('/').ToLowerInvariant();
        var query = QueryHelpers.ParseQuery(uri.Query);
        string? Param(string name) => query.TryGetValue(name, out var v) && v.Count > 0 ? v[0] : null;

        return route switch
        {
            "idota2fantasy/getplayerinfos/v001" => PlayerInfos(Param("account_ids"), db),
            "idota2teams/getteaminfos/v0002" => TeamInfos(Param("team_ids"), db),
            "idota2fantasy/getproplayerinfo/v001" => ProPlayerInfos(db),
            "idota2fantasy/getplayerinfo/v001" => SinglePlayerInfo(Param("account_id"), db),
            "idota2teams/getsingleteaminfo/v0002" => SingleTeamInfo(Param("team_id"), db),
            _ => null
        };
    }

    private static string CollapseSlashes(string path)
    {
        var sb = new StringBuilder(path.Length);
        foreach (var c in path)
        {
            if (c == '/' && sb.Length > 0 && sb[^1] == '/')
            {
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static string Error(string message)
    {
        return JsonSerializer.Serialize(new { success = false, message });
    }

    /// <summary>Parses a comma list of ids: null when the parameter is absent, otherwise either the ids or an error body.</summary>
    private static bool TryParseIds(string? raw, string name, out List<uint> ids, out string? answer)
    {
        ids = new List<uint>();
        answer = null;
        if (raw == null)
        {
            answer = "null";
            return false;
        }

        if (raw.Trim().Length == 0)
        {
            answer = Error("Missing " + name);
            return false;
        }

        if (raw.Length > MaxParameterLength)
        {
            answer = Error("Invalid " + name + " - too long.");
            return false;
        }

        var parts = raw.Split(',');
        if (parts.Length > MaxIds)
        {
            answer = Error("Invalid " + name + " - too many ids.");
            return false;
        }

        foreach (var part in parts)
        {
            if (!TryParseId(part, out var id))
            {
                answer = Error("Invalid " + name);
                return false;
            }

            ids.Add(id);
        }

        return true;
    }

    private static bool TryParseId(string? text, out uint id)
    {
        id = 0;
        return text != null && uint.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;
    }

    // ---- players ----

    private static string PlayerInfos(string? raw, DotaDB db)
    {
        if (!TryParseIds(raw, "account_ids", out var ids, out var answer))
        {
            return answer!;
        }

        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("player_infos");
            foreach (var id in ids)
            {
                var row = db.TryGetPlayerInfoRow(id);
                if (row == null)
                {
                    w.WriteStartArray();
                    w.WriteEndArray();
                }
                else
                {
                    WritePlayer(w, db, row);
                }
            }

            w.WriteEndArray();
            w.WriteBoolean("success", true);
            w.WriteEndObject();
        });
    }

    /// <summary>The saved players that belong to an existing team, under the wrapper without a success key.</summary>
    private static string ProPlayerInfos(DotaDB db)
    {
        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("player_infos");
            foreach (var row in db.ListPlayerInfoRows())
            {
                if (ResolveTeam(db, row, out _, out _))
                {
                    WritePlayer(w, db, row);
                }
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private static string SinglePlayerInfo(string? raw, DotaDB db)
    {
        if (raw == null || !TryParseId(raw, out var id))
        {
            return "null";
        }

        var row = db.TryGetPlayerInfoRow(id);
        if (row == null)
        {
            return "{\"name\":\"\"}";
        }

        return Write(w => WritePlayer(w, db, row));
    }

    /// <summary>The stored team of a player counts only when its row exists and the account is one of its members (the saved id goes stale when a team is removed).</summary>
    private static bool ResolveTeam(DotaDB db, DotaDB.PlayerInfoRow row, out DotaDB.TeamRow? team, out uint teamId)
    {
        team = null;
        if (!uint.TryParse(row.TeamId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out teamId) || teamId == 0)
        {
            teamId = 0;
            return false;
        }

        team = db.TryGetTeamRow(teamId.ToString(CultureInfo.InvariantCulture));
        if (team == null || !db.ListTeamMemberRows(team.TeamId).Any(m => m.AccountId == row.AccountId))
        {
            team = null;
            teamId = 0;
            return false;
        }

        return true;
    }

    private static void WritePlayer(Utf8JsonWriter w, DotaDB db, DotaDB.PlayerInfoRow row)
    {
        var inTeam = ResolveTeam(db, row, out var team, out var teamId);
        using var teamJson = inTeam ? ParseObject(team!.TeamJson) : null;
        w.WriteStartObject();
        w.WriteNumber("account_id", row.AccountId);
        w.WriteString("name", row.Name);
        w.WriteString("country_code", row.CountryCode);
        w.WriteNumber("fantasy_role", row.FantasyRole);
        w.WriteNumber("team_id", teamId);
        if (inTeam)
        {
            w.WriteString("team_name", team!.Name);
            w.WriteString("team_tag", team.Tag);
        }

        w.WriteString("sponsor", row.Sponsor);
        if (inTeam || row.RealName.Length > 0)
        {
            w.WriteString("real_name", row.RealName);
        }

        w.WriteNumber("total_earnings", 0);
        if (inTeam)
        {
            w.WriteString("team_abbreviation", Text(teamJson!.RootElement, "abbreviation"));
        }

        w.WriteBoolean("has_played_in_international", false);
        w.WriteEndObject();
    }

    // ---- teams ----

    private static string TeamInfos(string? raw, DotaDB db)
    {
        if (!TryParseIds(raw, "team_ids", out var ids, out var answer))
        {
            return answer!;
        }

        return Write(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("teams");
            foreach (var id in ids)
            {
                var team = db.TryGetTeamRow(id.ToString(CultureInfo.InvariantCulture));
                if (team == null)
                {
                    w.WriteStartArray();
                    w.WriteEndArray();
                }
                else
                {
                    WriteTeam(w, db, team);
                }
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private static string SingleTeamInfo(string? raw, DotaDB db)
    {
        if (raw == null || !TryParseId(raw, out var id))
        {
            return "null";
        }

        var team = db.TryGetTeamRow(id.ToString(CultureInfo.InvariantCulture));
        return team == null ? "null" : Write(w => WriteTeam(w, db, team));
    }

    private static void WriteTeam(Utf8JsonWriter w, DotaDB db, DotaDB.TeamRow team)
    {
        using var doc = ParseObject(team.TeamJson);
        var j = doc.RootElement;
        w.WriteStartObject();
        w.WriteStartArray("members");
        foreach (var m in db.ListTeamMemberRows(team.TeamId).OrderBy(m => m.AccountId))
        {
            var info = db.TryGetPlayerInfoRow(m.AccountId);
            w.WriteStartObject();
            w.WriteNumber("account_id", m.AccountId);
            w.WriteNumber("time_joined", UnixSeconds(m.UpdatedAtUtc));
            w.WriteBoolean("admin", m.Role == 1);
            w.WriteString("pro_name", info?.Name ?? "");
            w.WriteNumber("role", info?.FantasyRole ?? 0);
            w.WriteString("real_name", info?.RealName ?? "");
            w.WriteEndObject();
        }

        w.WriteEndArray();
        if (uint.TryParse(team.TeamId, NumberStyles.None, CultureInfo.InvariantCulture, out var teamId))
        {
            w.WriteNumber("team_id", teamId);
        }
        else
        {
            w.WriteNumber("team_id", 0);
        }

        w.WriteString("name", team.Name);
        w.WriteString("tag", team.Tag);
        w.WriteNumber("time_created", UnixSeconds(team.CreatedAtUtc));
        w.WriteBoolean("pro", true);
        w.WriteString("ugc_logo", LogoHandle(j, "logo", "teamLogo"));
        w.WriteString("ugc_base_logo", LogoHandle(j, "baseLogo"));
        w.WriteString("ugc_banner_logo", LogoHandle(j, "bannerLogo"));
        w.WriteString("ugc_sponsor_logo", LogoHandle(j, "sponsorLogo"));
        w.WriteString("country_code", Text(j, "countryCode"));
        w.WriteString("url", Text(j, "url"));
        w.WriteNumber("wins", Long(j, "wins"));
        w.WriteNumber("losses", Long(j, "losses"));
        w.WriteNumber("games_played_total", Long(j, "gamesPlayedTotal"));
        w.WriteNumber("games_played_matchmaking", Long(j, "gamesPlayedMatchmaking"));
        w.WriteNumber("region", Long(j, "region"));
        w.WriteString("abbreviation", Text(j, "abbreviation"));
        w.WriteEndObject();
    }

    // ---- helpers ----

    private static string Write(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            body(w);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static JsonDocument ParseObject(string? json)
    {
        try
        {
            var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc;
            }

            doc.Dispose();
        }
        catch (JsonException)
        {
        }

        return JsonDocument.Parse("{}");
    }

    private static bool TryGet(JsonElement o, string name, out JsonElement value)
    {
        return o.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null && value.ValueKind != JsonValueKind.Undefined;
    }

    private static string Text(JsonElement o, string name)
    {
        return TryGet(o, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static long Long(JsonElement o, string name)
    {
        return TryGet(o, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }

    /// <summary>A 64-bit handle as the decimal string (a string or an integer in the stored JSON, never read as a double), "0" when absent.</summary>
    private static string LogoHandle(JsonElement o, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGet(o, name, out var v))
            {
                continue;
            }

            if (v.ValueKind == JsonValueKind.String && ulong.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s))
            {
                return s.ToString(CultureInfo.InvariantCulture);
            }

            if (v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var n))
            {
                return n.ToString(CultureInfo.InvariantCulture);
            }
        }

        return "0";
    }

    private static long UnixSeconds(string? iso)
    {
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t.ToUnixTimeSeconds() : 0;
    }
}
