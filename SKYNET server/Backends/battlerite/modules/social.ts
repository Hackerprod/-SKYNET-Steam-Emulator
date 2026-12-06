// Social graph (follow / unfollow, follower lists) and the social events of the game. State: follows/<userId> and
// followers/<userId> (bounded id lists). The timeline never has entries: nothing can be posted.
import { store } from "../../framework/backend";
import { loadAccount } from "./accounts";
import { secured } from "./boot";
import { errorReply, ok } from "./http";
import { MAX_FOLLOWERS, MAX_FOLLOWS } from "./limits";
import { IdListDoc } from "./types";
import { bodyObject, pick } from "./wire";

// An id given as a JSON number or a decimal string (the game sends user ids of the social calls as strings).
export function anyId(value: unknown): number | null {
    let n: number;
    if (typeof value === "number") {
        n = value as number;
    } else if (typeof value === "string" && /^[0-9]{1,16}$/.test(value as string)) {
        n = Number(value);
    } else {
        return null;
    }
    return Math.floor(n) === n && n >= 1 && n <= 9007199254740991 ? n : null;
}

export function load(collection: string, id: number): number[] {
    const doc: IdListDoc | null = store.get(collection, String(id));
    return doc == null ? [] : doc.ids;
}

function save(collection: string, id: number, ids: number[]): void {
    store.put(collection, String(id), { ids: ids });
}

function socialProfile(id: number, viewer: number): Record<string, unknown> | null {
    const account = loadAccount(id);
    if (account == null) {
        return null;
    }
    const following = load("follows", id);
    const followers = load("followers", id);
    return {
        userId: String(id),
        name: account.name,
        title: account.title,
        picture: account.picture,
        numPosts: 0,
        numFollowing: following.length,
        numFollowers: followers.length,
        following: followers.indexOf(viewer) >= 0,
        followedBy: following.indexOf(viewer) >= 0
    };
}

export const handleSocialUsers = secured((req, session) => {
    const body = bodyObject(req);
    const raw = body == null ? undefined : pick(body, "users");
    if (!Array.isArray(raw)) {
        return errorReply(400, "invalid request");
    }
    const users: unknown[] = [];
    for (const item of raw as unknown[]) {
        const id = anyId(item);
        const profile = id == null || users.length >= 64 ? null : socialProfile(id, session.userId);
        if (profile != null) {
            users.push(profile);
        }
    }
    return ok({ users: users });
});

export const handleFollow = secured((req, session) => {
    const body = bodyObject(req);
    const target = body == null ? null : anyId(pick(body, "userId"));
    if (target == null || target === session.userId || loadAccount(target) == null) {
        return ok({ success: false });
    }
    const mine = load("follows", session.userId);
    if (mine.indexOf(target) >= 0) {
        return ok({ success: true });
    }
    if (mine.length >= MAX_FOLLOWS) {
        return ok({ success: false });
    }
    const theirs = load("followers", target);
    if (theirs.length >= MAX_FOLLOWERS) {
        return ok({ success: false });
    }
    theirs.push(session.userId);
    save("followers", target, theirs);
    mine.push(target);
    save("follows", session.userId, mine);
    return ok({ success: true });
});

export const handleUnfollow = secured((req, session) => {
    const body = bodyObject(req);
    const target = body == null ? null : anyId(pick(body, "userId"));
    if (target == null) {
        return ok({ success: false });
    }
    // Documents are written only when the list really changes.
    const mine = load("follows", session.userId);
    if (mine.indexOf(target) >= 0) {
        save(
            "follows",
            session.userId,
            mine.filter((i) => i !== target)
        );
    }
    const theirs = load("followers", target);
    if (theirs.indexOf(session.userId) >= 0) {
        save(
            "followers",
            target,
            theirs.filter((i) => i !== session.userId)
        );
    }
    return ok({ success: true });
});

// followers / following of `user_id` (default: the caller), at most 50 per answer; a cursor is the number of entries
// already read.
function userList(collection: string) {
    return secured((req, session) => {
        const asked = anyId(req.queryParam("user_id"));
        const id = asked == null ? session.userId : asked;
        const cursor = Math.max(0, Number(req.queryParam("cursor") ?? "0") || 0);
        const wanted = Math.min(50, Math.max(1, Number(req.queryParam("count") ?? "50") || 50));
        const ids = load(collection, id);
        const users: unknown[] = [];
        for (let i = cursor; i < ids.length && users.length < wanted; i++) {
            const profile = socialProfile(ids[i], session.userId);
            if (profile != null) {
                users.push(profile);
            }
        }
        const end = Math.min(ids.length, cursor + wanted);
        return ok({ users: users, nextCursor: end < ids.length ? end : 0 });
    });
}

export const handleFollowers = userList("followers");
export const handleFollowing = userList("follows");

// The quest version the game keeps; the events do not create quests here.
export const handleFriendEvent = secured(() => ok({ newQuestVersion: 1 }));

export const handleTimeline = secured(() => ok({ entries: [], users: [] }));
