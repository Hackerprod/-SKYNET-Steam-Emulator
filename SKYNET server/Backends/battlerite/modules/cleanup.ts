// Removes the social and team rows of an account that is being deleted (guest eviction), so churn leaves no orphans.
import { store } from "../../framework/backend";
import { IdListDoc, TeamDoc } from "./types";

function ids(collection: string, id: number): number[] {
    const doc: IdListDoc | null = store.get(collection, String(id));
    return doc == null ? [] : doc.ids;
}

// Drops `gone` from the list of `owner`; the document goes when the list becomes empty.
function without(collection: string, owner: number, gone: number): void {
    const list = ids(collection, owner);
    if (list.indexOf(gone) < 0) {
        return;
    }
    const rest = list.filter((i) => i !== gone);
    if (rest.length === 0) {
        store.delete(collection, String(owner));
    } else {
        store.put(collection, String(owner), { ids: rest });
    }
}

export function purgeSocial(userId: number): void {
    for (const other of ids("follows", userId)) {
        without("followers", other, userId);
    }
    for (const other of ids("followers", userId)) {
        without("follows", other, userId);
    }
    store.delete("follows", String(userId));
    store.delete("followers", String(userId));
    // Teams the account belongs to disappear with it, and so do their keys and the other members' references.
    for (const teamId of ids("teamsOf", userId)) {
        const team: TeamDoc | null = store.get("teams", String(teamId));
        if (team != null) {
            for (const m of team.members) {
                without("teamsOf", m, teamId);
            }
            without("teamsBy", team.creator, teamId);
            store.delete("teamKey", `${team.season}:${team.members.join(",")}`);
            store.delete("teams", String(teamId));
        }
    }
    store.delete("teamsOf", String(userId));
    store.delete("teamsBy", String(userId));
}

// The public lobby of an account goes with it (the chat state is memory-like and expires on its own).
export function purgeLobby(userId: number): void {
    const mine: { id: string } | null = store.get("lobbyOf", String(userId));
    if (mine != null) {
        const row: { owner: number } | null = store.get("lobbies", mine.id);
        if (row != null && row.owner === userId) {
            store.delete("lobbies", mine.id);
        }
        store.delete("lobbyOf", String(userId));
    }
}
