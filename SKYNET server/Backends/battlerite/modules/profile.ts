// Legal terms, names and profile settings of the logged-in account. Answers are synthetic; state lives in the account
// documents (accounts/<id>, names/<lowercase name>) and the inventory.
import { store, time } from "../../framework/backend";
import { loadAccount, loadInventory } from "./accounts";
import { secured } from "./boot";
import { errorReply, ok } from "./http";
import { grantLegal } from "./inventory";
import { MAX_NAME_CHARS, MIN_NAME_CHARS } from "./limits";
import { bodyObject, pick, safeId } from "./wire";
import { profileOf } from "./wire";

// Accepts the terms of service, the privacy policy and the age check in one step (v1 and v2 differ only in the client).
export const handleLegalAgree = secured((_req, session) => {
    const inventory = loadInventory(session.userId);
    if (inventory == null) {
        return errorReply(404, "account data missing");
    }
    if (grantLegal(inventory)) {
        store.put("inventory", String(session.userId), inventory);
    }
    return ok({ success: true });
});

// Terms of service and privacy policy alone: same stored state, answered with the inventory version.
export const handleAgreeVersion = secured((_req, session) => {
    const inventory = loadInventory(session.userId);
    if (inventory == null) {
        return errorReply(404, "account data missing");
    }
    if (grantLegal(inventory)) {
        store.put("inventory", String(session.userId), inventory);
    }
    return ok({ inventoryVersion: inventory.version });
});

// A name is 3 to 20 characters of letters, digits, space, dash, dot and underscore; no leading or trailing space.
function validName(name: string): boolean {
    return (
        name.length >= MIN_NAME_CHARS &&
        name.length <= MAX_NAME_CHARS &&
        name === name.trim() &&
        /^[A-Za-z0-9 ._-]+$/.test(name)
    );
}

// The default names of accounts ("Player1000", "Guest1000") are reserved so a name never collides with one.
function reserved(name: string): boolean {
    return /^(player|guest)[0-9]+$/i.test(name);
}

function takenBy(name: string): number | null {
    const row: { userId: number } | null = store.get("names", name.toLowerCase());
    return row == null ? null : row.userId;
}

// NameAvailableResponse.Result: 0 available, 1 unavailable, 2 invalid.
export const handleNameAvailable = secured((req) => {
    const body = bodyObject(req);
    const name = body == null ? undefined : pick(body, "name");
    if (typeof name !== "string" || !validName(name as string)) {
        return ok({ result: 2 });
    }
    return ok({ result: takenBy(name as string) != null || reserved(name as string) ? 1 : 0 });
});

// UpdateUserNameResponse.Result: 1 success, 5 same name, 8 duplicate. No token is consumed.
export const handleNameChange = secured((req, session) => {
    const body = bodyObject(req);
    const name = body == null ? undefined : pick(body, "newName");
    if (typeof name !== "string" || !validName(name as string)) {
        return errorReply(400, "invalid name");
    }
    const wanted = name as string;
    if (wanted === session.account.name) {
        return ok({ result: 5 });
    }
    if (reserved(wanted) || (takenBy(wanted) != null && takenBy(wanted) !== session.userId)) {
        return ok({ result: 8 });
    }
    const account = loadAccount(session.userId);
    if (account == null) {
        return errorReply(404, "account data missing");
    }
    store.put("names", wanted.toLowerCase(), { userId: session.userId });
    if (account.name.toLowerCase() !== wanted.toLowerCase()) {
        store.delete("names", account.name.toLowerCase());
    }
    account.name = wanted;
    account.lastSeen = time.nowMs();
    store.put("accounts", String(session.userId), account);
    return ok({ result: 1 });
});

export const handleProfileId = secured((req) => {
    const name = req.queryParam("name");
    if (name == null) {
        return errorReply(400, "invalid request");
    }
    const id = takenBy(name);
    return ok(id == null ? {} : { userId: id });
});

// Sets one numeric field of the own account.
function setting(field: "title" | "picture" | "displayFlags", bodyField: string) {
    return secured((req, session) => {
        const body = bodyObject(req);
        const value = body == null ? undefined : pick(body, bodyField);
        if (typeof value !== "number" || Math.floor(value as number) !== value || (value as number) < 0) {
            return errorReply(400, "invalid request");
        }
        if ((value as number) > 2147483647) {
            return errorReply(400, "invalid request");
        }
        const account = loadAccount(session.userId);
        if (account == null) {
            return errorReply(404, "account data missing");
        }
        account[field] = value as number;
        store.put("accounts", String(session.userId), account);
        return ok({});
    });
}

export const handleSetTitle = setting("title", "title");
export const handleSetPicture = setting("picture", "picture");
export const handleSetDisplayFlags = setting("displayFlags", "displayFlags");

export const handleEmailState = secured(() =>
    ok({
        useEmailVerification: false,
        verifyTime: 0,
        resendTime: 0,
        state: 3,
        email: "",
        flags: 0,
        firstVerification: false
    })
);

export const handleNewsletter = secured((_req, session) => {
    const inventory = loadInventory(session.userId);
    return ok({
        success: false,
        rewardList: [],
        otherList: [],
        newInventoryVersion: inventory == null ? 1 : inventory.version
    });
});

// Public profile of another account by id (own server only), reused by the social answers.
export function publicProfile(id: number): { userId: string; name: string; title: number; picture: number } | null {
    if (safeId(id) == null) {
        return null;
    }
    const account = loadAccount(id);
    if (account == null) {
        return null;
    }
    const p = profileOf(account);
    return { userId: p.userId, name: p.name, title: p.title, picture: p.picture };
}
