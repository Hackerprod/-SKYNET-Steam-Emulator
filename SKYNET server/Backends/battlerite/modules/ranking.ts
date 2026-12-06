// Ranked teams and leaderboards. A team is a set of 1 to 3 accounts of this server for one season; it starts unranked
// and keeps no results (no match is ever played here), so every rating is zero. State: teams/<teamId>,
// teamsOf/<userId>, teamKey/<season>:<sorted member ids>, meta/teamCounter.
import { store } from "../../framework/backend";
import { loadAccount } from "./accounts";
import { secured } from "./boot";
import { errorReply, ok } from "./http";
import {
    FIRST_TEAM_ID,
    MAX_LEADERBOARD_ROWS,
    MAX_LEADERBOARD_TEAMS,
    MAX_NAME_CHARS,
    MAX_TEAMS_PER_USER,
    MAX_TEAM_MEMBERS,
    MIN_NAME_CHARS
} from "./limits";
import { anyId, load } from "./social";
import { TeamDoc, TeamsOfDoc } from "./types";
import { bodyObject, pick, safeId } from "./wire";

const MAX_LIST = 32;

function loadTeam(id: number): TeamDoc | null {
    return store.get("teams", String(id));
}

function teamIdsOf(userId: number): number[] {
    const doc: TeamsOfDoc | null = store.get("teamsOf", String(userId));
    return doc == null ? [] : doc.ids;
}

function rankingData(type: string, placementGamesLeft: number): Record<string, unknown> {
    return {
        rankingType: type,
        league: 0,
        division: 0,
        divisionRating: 0,
        topLeague: 0,
        topDivision: 0,
        topDivisionRating: 0,
        wins: 0,
        losses: 0,
        placementGamesLeft: placementGamesLeft,
        champions: [],
        championCompositions: []
    };
}

export function wireTeam(team: TeamDoc): Record<string, unknown> {
    return {
        teamID: team.teamID,
        members: team.members,
        name: team.name,
        avatar: team.avatar,
        freeNameChangesOwned: 1,
        teamVersion: team.version,
        rankingTypeDatas: [rankingData("UNRANKED", 0), rankingData("RANKED", 10)]
    };
}

// The older single-ranking team document that GetTeam answers with.
function wireTeamV1(team: TeamDoc): Record<string, unknown> {
    return {
        teamID: team.teamID,
        name: team.name,
        avatar: team.avatar,
        league: 0,
        division: 0,
        divisionRating: 0,
        topLeague: 0,
        topDivision: 0,
        topDivisionRating: 0,
        wins: 0,
        losses: 0,
        placementGamesLeft: 10,
        members: team.members,
        champions: [],
        championCompositions: [],
        freeNameChangesOwned: 1
    };
}

function idsOf(body: Record<string, unknown> | null, field: string): number[] {
    const raw = body == null ? undefined : pick(body, field);
    const out: number[] = [];
    if (Array.isArray(raw)) {
        for (const item of raw as unknown[]) {
            const id = anyId(item);
            if (id != null && out.length < MAX_LIST && out.indexOf(id) < 0) {
                out.push(id);
            }
        }
    }
    return out;
}

export const handleTeamsOfUsers = secured((req) => {
    const body = bodyObject(req);
    const season = body == null ? undefined : pick(body, "season");
    const teams: unknown[] = [];
    const seen: number[] = [];
    for (const user of idsOf(body, "users")) {
        for (const id of teamIdsOf(user)) {
            const team = loadTeam(id);
            if (team != null && seen.indexOf(id) < 0 && (typeof season !== "number" || team.season === season)) {
                seen.push(id);
                teams.push(wireTeam(team));
            }
        }
    }
    return ok({ teams: teams });
});

function byIds(ids: number[]): unknown[] {
    const teams: unknown[] = [];
    for (const id of ids) {
        const team = loadTeam(id);
        if (team != null) {
            teams.push(wireTeam(team));
        }
    }
    return teams;
}

export const handleTeamsFromIds = secured((req) => ok({ teams: byIds(idsOf(bodyObject(req), "teamIds")) }));

export const handleTeam = secured((req) => {
    const body = bodyObject(req);
    const id = body == null ? null : anyId(pick(body, "teamID"));
    const team = id == null ? null : loadTeam(id);
    return team == null ? errorReply(404, "team not found") : ok({ team: wireTeamV1(team) });
});

export const handleTeamCreate = secured((req, session) => {
    const body = bodyObject(req);
    const members = idsOf(body, "members");
    const seasonValue = body == null ? undefined : pick(body, "season");
    const season =
        typeof seasonValue === "number" && Math.floor(seasonValue as number) === seasonValue
            ? (seasonValue as number)
            : 0;
    if (members.indexOf(session.userId) < 0) {
        members.push(session.userId);
    }
    members.sort((a, b) => a - b);
    if (members.length > MAX_TEAM_MEMBERS) {
        return errorReply(400, "too many members");
    }
    for (const m of members) {
        if (loadAccount(m) == null) {
            return errorReply(400, "unknown member");
        }
        // A member other than the caller must already follow the caller (consent).
        if (m !== session.userId && load("follows", m).indexOf(session.userId) < 0) {
            return errorReply(403, "member has not agreed");
        }
    }
    const key = `${season}:${members.join(",")}`;
    const known: { teamID: number } | null = store.get("teamKey", key);
    const existing = known == null ? null : loadTeam(known.teamID);
    if (existing != null) {
        return ok({ team: wireTeam(existing) });
    }
    // The limit counts the teams the caller created, never teams others made with the caller as a member.
    const created = load("teamsBy", session.userId);
    if (created.length >= MAX_TEAMS_PER_USER) {
        return errorReply(400, "team limit reached");
    }
    const counter: { next: number } | null = store.get("meta", "teamCounter");
    const id = counter == null ? FIRST_TEAM_ID : counter.next;
    store.put("meta", "teamCounter", { next: id + 1 });
    const team: TeamDoc = {
        teamID: id,
        members: members,
        name: "Team" + String(id),
        avatar: 0,
        season: season,
        version: 1,
        creator: session.userId
    };
    store.put("teams", String(id), team);
    store.put("teamKey", key, { teamID: id });
    created.push(id);
    store.put("teamsBy", String(session.userId), { ids: created });
    for (const m of members) {
        const ids = teamIdsOf(m);
        ids.push(id);
        store.put("teamsOf", String(m), { ids: ids });
    }
    return ok({ team: wireTeam(team) });
});

export const handleTeamRepair = secured((req, session) => {
    const body = bodyObject(req);
    const id = body == null ? null : anyId(pick(body, "teamID"));
    const team = id == null ? null : loadTeam(id);
    if (team == null || team.members.indexOf(session.userId) < 0) {
        return errorReply(404, "team not found");
    }
    return ok({ anyRepairNeeded: false, team: wireTeam(team) });
});

// Changes one field of a team the caller belongs to.
function teamEdit(apply: (team: TeamDoc, body: Record<string, unknown>) => boolean) {
    return secured((req, session) => {
        const body = bodyObject(req);
        const id = body == null ? null : anyId(pick(body, "teamID"));
        const team = id == null ? null : loadTeam(id);
        if (body == null || team == null || team.members.indexOf(session.userId) < 0) {
            return ok({ success: false });
        }
        if (!apply(team, body)) {
            return ok({ success: false });
        }
        team.version = team.version + 1;
        store.put("teams", String(team.teamID), team);
        return ok({ success: true });
    });
}

export const handleTeamAvatar = teamEdit((team, body) => {
    const avatar = safeId(pick(body, "newAvatar"));
    if (avatar == null || avatar > 2147483647) {
        return false;
    }
    team.avatar = avatar;
    return true;
});

export const handleTeamName = teamEdit((team, body) => {
    const name = pick(body, "newName");
    if (typeof name !== "string") {
        return false;
    }
    const text = name as string;
    if (
        text.length < MIN_NAME_CHARS ||
        text.length > MAX_NAME_CHARS ||
        text !== text.trim() ||
        !/^[A-Za-z0-9 ._-]+$/.test(text)
    ) {
        return false;
    }
    team.name = text;
    return true;
});

// Teams of this server in id order; the range is [start, end) and at most MAX_LEADERBOARD_ROWS rows.
export const handleLeaderboard = secured((req) => {
    const body = bodyObject(req);
    const startValue = body == null ? undefined : pick(body, "start");
    const endValue = body == null ? undefined : pick(body, "end");
    const start = typeof startValue === "number" ? Math.max(0, Math.floor(startValue as number)) : 0;
    const end = typeof endValue === "number" ? Math.floor(endValue as number) : start + 10;
    const rows: { id: string }[] = store.list("teams", "", MAX_LEADERBOARD_TEAMS);
    const ids = rows.map((r) => Number(r.id)).sort((a, b) => a - b);
    const entries: { teamId: number }[] = [];
    for (let i = start; i < ids.length && i < end && entries.length < MAX_LEADERBOARD_ROWS; i++) {
        entries.push({ teamId: ids[i] });
    }
    return ok({ entryData: entries });
});
